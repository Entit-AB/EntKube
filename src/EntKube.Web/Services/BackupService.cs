using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using EntKube.Web.Data;
using EntKube.Web.Data.Backup;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EntKube.Web.Services;

/// <summary>
/// Exports the full EntKube app state to a gzip-compressed JSON bundle and
/// restores it on a target installation. Secrets are decrypted during export
/// and re-encrypted with fresh DEKs on restore — the bundle does not carry
/// the root key, but it does carry plaintext secret values, so treat it as
/// sensitive material (encrypt at rest, restrict access).
/// </summary>
public class BackupService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    VaultEncryptionService encryption,
    ILogger<BackupService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    /// <summary>
    /// How much of the audit trail a bundle carries.
    ///
    /// <para>A year, because the reason to carry audit events at all is the question asked long
    /// after the fact — who scaled this, who deleted that — and a year is the horizon the rest of
    /// the product treats as "recent" for evidence. The alternative to a window was a second file
    /// in the bundle, which changes its shape, its restore path and every consumer of it to carry
    /// history that is mostly never read.</para>
    ///
    /// <para>It is a deliberate, stated partial loss: a migration keeps the last year and not the
    /// one before it. That is written in the release notes rather than discovered by someone
    /// looking for a two-year-old event.</para>
    /// </summary>
    public static readonly TimeSpan AuditRetention = TimeSpan.FromDays(365);

    // ── Export ──────────────────────────────────────────────────────────────

    public async Task<byte[]> ExportAsync(string performedBy)
    {
        await using ApplicationDbContext db = dbFactory.CreateDbContext();

        // Unseal every tenant's DEK so we can decrypt individual secrets.
        Dictionary<Guid, byte[]> dekByVaultId = [];
        List<VaultRecord> vaultRecords = [];

        foreach (SecretVault vault in await db.SecretVaults.AsNoTracking().ToListAsync())
        {
            byte[] dek = encryption.UnsealDataKey(vault.EncryptedDataKey, vault.Nonce);
            dekByVaultId[vault.Id] = dek;
            vaultRecords.Add(new VaultRecord { Id = vault.Id, TenantId = vault.TenantId, CreatedAt = vault.CreatedAt });
        }

        // Computed here rather than in the query: EF cannot translate a TimeSpan subtraction, and
        // one cutoff for the whole export is also the honest reading — a bundle is a moment.
        DateTime auditSince = DateTime.UtcNow - AuditRetention;

        List<VaultSecretRecord> secretRecords = [];
        Dictionary<Guid, Guid> vaultIdBySecretId = [];
        foreach (VaultSecret s in await db.VaultSecrets.AsNoTracking().ToListAsync())
        {
            vaultIdBySecretId[s.Id] = s.VaultId;
            if (!dekByVaultId.TryGetValue(s.VaultId, out byte[]? dek))
            {
                logger.LogWarning("VaultSecret {Id} references unknown vault {VaultId} — skipping.", s.Id, s.VaultId);
                continue;
            }
            string plaintext = encryption.Decrypt(dek, s.EncryptedValue, s.Nonce);
            secretRecords.Add(new VaultSecretRecord(
                s.Id, s.VaultId, s.Name, plaintext,
                s.AppId, s.ComponentId, s.StorageLinkId, s.OpenStackConnectionId,
                s.CnpgClusterId, s.CnpgDatabaseId, s.MongoDatabaseId, s.MongoClusterId,
                s.RegisteredPostgresDatabaseId, s.RabbitMQClusterId,
                s.RedisClusterId, s.VpnRemoteEndpointId, s.GitRepositoryId, s.CustomerGitCredentialId,
                s.KafkaClusterId, s.OwnerClusterId, s.EnvironmentId, s.SupportMailboxId, s.SecretType,
                s.SyncToKubernetes, s.KubernetesClusterId, s.KubernetesSecretName, s.KubernetesNamespace,
                s.CreatedAt, s.UpdatedAt, s.IssueTrackerId));
        }

        List<DockerCredentialRecord> credRecords = [];
        foreach (DockerRegistryCredential c in await db.DockerRegistryCredentials.AsNoTracking().ToListAsync())
        {
            if (!dekByVaultId.TryGetValue(c.VaultId, out byte[]? dek))
            {
                logger.LogWarning("DockerCredential {Id} references unknown vault {VaultId} — skipping.", c.Id, c.VaultId);
                continue;
            }
            string plainPassword = encryption.Decrypt(dek, c.EncryptedPassword, c.PasswordNonce);
            credRecords.Add(new DockerCredentialRecord(
                c.Id, c.VaultId, c.Name, c.RegistryType, c.Server, c.Username, plainPassword,
                c.Email, c.AppId, c.KubernetesClusterId, c.KubernetesSecretName, c.KubernetesNamespace,
                c.CreatedAt, c.UpdatedAt));
        }

        List<VaultSecretVersionRecord> versionRecords = [];
        foreach (VaultSecretVersion v in await db.VaultSecretVersions.AsNoTracking().ToListAsync())
        {
            if (!vaultIdBySecretId.TryGetValue(v.SecretId, out Guid vaultId) ||
                !dekByVaultId.TryGetValue(vaultId, out byte[]? dek))
            {
                logger.LogWarning("VaultSecretVersion {Id} references unknown secret {SecretId} — skipping.", v.Id, v.SecretId);
                continue;
            }
            string plaintext = encryption.Decrypt(dek, v.EncryptedValue, v.Nonce);
            versionRecords.Add(new VaultSecretVersionRecord(
                v.Id, v.SecretId, v.VersionNumber, plaintext, v.CreatedBy, v.CreatedAt));
        }

        List<UserRecord> userRecords = (await db.Users.AsNoTracking().ToListAsync())
            .Select(u => new UserRecord(
                u.Id, u.UserName, u.Email, u.PasswordHash, u.EmailConfirmed,
                u.NormalizedUserName, u.NormalizedEmail, u.SecurityStamp, u.ConcurrencyStamp,
                u.PhoneNumber, u.PhoneNumberConfirmed, u.TwoFactorEnabled,
                u.LockoutEnd, u.LockoutEnabled, u.AccessFailedCount))
            .ToList();

        List<RoleRecord> roleRecords = (await db.Roles.AsNoTracking().ToListAsync())
            .Select(r => new RoleRecord(r.Id, r.Name, r.NormalizedName, r.ConcurrencyStamp))
            .ToList();

        List<UserRoleRecord> userRoleRecords = (await db.Set<IdentityUserRole<string>>().AsNoTracking().ToListAsync())
            .Select(ur => new UserRoleRecord(ur.UserId, ur.RoleId))
            .ToList();

        BackupBundle bundle = new()
        {
            CreatedBy = performedBy,
            CreatedAt = DateTime.UtcNow,
            Users = userRecords,
            Roles = roleRecords,
            UserRoles = userRoleRecords,
            Tenants = await db.Tenants.AsNoTracking().ToListAsync(),
            TenantRoles = await db.TenantRoles.AsNoTracking().ToListAsync(),
            TenantMemberships = await db.TenantMemberships.AsNoTracking().ToListAsync(),
            Groups = await db.Groups.AsNoTracking().ToListAsync(),
            GroupMemberships = await db.GroupMemberships.AsNoTracking().ToListAsync(),
            Environments = await db.Environments.AsNoTracking().ToListAsync(),
            Customers = await db.Customers.AsNoTracking().ToListAsync(),
            CustomerEnvironments = await db.CustomerEnvironments.AsNoTracking().ToListAsync(),
            CustomerAccesses = await db.CustomerAccesses.AsNoTracking().ToListAsync(),
            Apps = await db.Apps.AsNoTracking().ToListAsync(),
            AppEnvironments = await db.AppEnvironments.AsNoTracking().ToListAsync(),
            AppNetworkPolicies = await db.AppNetworkPolicies.AsNoTracking().ToListAsync(),
            AppQuotas = await db.AppQuotas.AsNoTracking().ToListAsync(),
            AppRbacPolicies = await db.AppRbacPolicies.AsNoTracking().ToListAsync(),
            AppRbacRules = await db.AppRbacRules.AsNoTracking().ToListAsync(),
            KyvernoPolicies = await db.KyvernoPolicies.AsNoTracking().ToListAsync(),
            KedaScalers = await db.KedaScalers.AsNoTracking().ToListAsync(),
            AppRoutes = await db.AppRoutes.AsNoTracking().ToListAsync(),
            AppDeploymentRoutes = await db.AppDeploymentRoutes.AsNoTracking().ToListAsync(),
            AppL4Routes = await db.AppL4Routes.AsNoTracking().ToListAsync(),
            VmRoutes = await db.VmRoutes.AsNoTracking().ToListAsync(),
            AppServicePorts = await db.AppServicePorts.AsNoTracking().ToListAsync(),
            ConnectivityRules = await db.ConnectivityRules.AsNoTracking().ToListAsync(),
            ExternalDependencies = await db.ExternalDependencies.AsNoTracking().ToListAsync(),
            AppAllowedDatabases = await db.AppAllowedDatabases.AsNoTracking().ToListAsync(),
            AppAllowedCaches = await db.AppAllowedCaches.AsNoTracking().ToListAsync(),
            AppAllowedStorages = await db.AppAllowedStorages.AsNoTracking().ToListAsync(),
            KubernetesClusters = await db.KubernetesClusters.AsNoTracking().ToListAsync(),
            ClusterComponents = await db.ClusterComponents.AsNoTracking().ToListAsync(),
            ExternalRoutes = await db.ExternalRoutes.AsNoTracking().ToListAsync(),
            OpenStackConnections = await db.OpenStackConnections.AsNoTracking().ToListAsync(),
            StorageLinks = await db.StorageLinks.AsNoTracking().ToListAsync(),
            AppDeployments = await db.AppDeployments.AsNoTracking().ToListAsync(),
            AuditEvents = await db.AuditEvents.AsNoTracking()
                .Where(a => a.OccurredAt >= auditSince)
                .ToListAsync(),
            DeploymentManifests = await db.DeploymentManifests.AsNoTracking().ToListAsync(),
            StorageBindings = await db.StorageBindings.AsNoTracking().ToListAsync(),
            CnpgClusters = await db.CnpgClusters.AsNoTracking().ToListAsync(),
            CnpgDatabases = await db.CnpgDatabases.AsNoTracking().ToListAsync(),
            MongoClusters = await db.MongoClusters.AsNoTracking().ToListAsync(),
            MongoDatabases = await db.MongoDatabases.AsNoTracking().ToListAsync(),
            RabbitMQClusters = await db.RabbitMQClusters.AsNoTracking().ToListAsync(),
            RegisteredPostgresInstances = await db.RegisteredPostgresInstances.AsNoTracking().ToListAsync(),
            RegisteredPostgresDatabases = await db.RegisteredPostgresDatabases.AsNoTracking().ToListAsync(),
            DatabaseBindings = await db.DatabaseBindings.AsNoTracking().ToListAsync(),
            MessagingBindings = await db.MessagingBindings.AsNoTracking().ToListAsync(),
            GitRepositories = await db.GitRepositories.AsNoTracking().ToListAsync(),
            GitKnownHosts = await db.GitKnownHosts.AsNoTracking().ToListAsync(),
            CustomerGitCredentials = await db.CustomerGitCredentials.AsNoTracking().ToListAsync(),
            CustomerGitRepoPolicies = await db.CustomerGitRepoPolicies.AsNoTracking().ToListAsync(),
            RedisClusters = await db.RedisClusters.AsNoTracking().ToListAsync(),
            CacheBindings = await db.CacheBindings.AsNoTracking().ToListAsync(),
            KafkaClusters = await db.KafkaClusters.AsNoTracking().ToListAsync(),
            KafkaTopics = await db.KafkaTopics.AsNoTracking().ToListAsync(),
            KafkaUsers = await db.KafkaUsers.AsNoTracking().ToListAsync(),
            KafkaBindings = await db.KafkaBindings.AsNoTracking().ToListAsync(),
            ElasticsearchClusters = await db.ElasticsearchClusters.AsNoTracking().ToListAsync(),
            ElasticsearchIlmPolicies = await db.ElasticsearchIlmPolicies.AsNoTracking().ToListAsync(),
            ElasticsearchUsers = await db.ElasticsearchUsers.AsNoTracking().ToListAsync(),
            ElasticsearchBindings = await db.ElasticsearchBindings.AsNoTracking().ToListAsync(),
            ElasticsearchKibanaSpaces = await db.ElasticsearchKibanaSpaces.AsNoTracking().ToListAsync(),
            ElasticsearchRemoteLinks = await db.ElasticsearchRemoteLinks.AsNoTracking().ToListAsync(),
            ElasticsearchIngestPipelines = await db.ElasticsearchIngestPipelines.AsNoTracking().ToListAsync(),
            ElasticsearchDataViews = await db.ElasticsearchDataViews.AsNoTracking().ToListAsync(),
            VpnTunnels = await db.VpnTunnels.AsNoTracking().ToListAsync(),
            VpnLocalEndpoints = await db.VpnLocalEndpoints.AsNoTracking().ToListAsync(),
            VpnRemoteEndpoints = await db.VpnRemoteEndpoints.AsNoTracking().ToListAsync(),
            KeycloakComponentConfigs = await db.KeycloakComponentConfigs.AsNoTracking().ToListAsync(),
            KeycloakThemes = await db.KeycloakThemes.AsNoTracking().ToListAsync(),
            KeycloakRealms = await db.KeycloakRealms.AsNoTracking().ToListAsync(),
            HarborComponentConfigs = await db.HarborComponentConfigs.AsNoTracking().ToListAsync(),
            HarborProjects = await db.HarborProjects.AsNoTracking().ToListAsync(),
            NotificationChannels = await db.NotificationChannels.AsNoTracking().ToListAsync(),
            SlaTargets = await db.SlaTargets.AsNoTracking().ToListAsync(),
            MaintenanceWindows = await db.MaintenanceWindows.AsNoTracking().ToListAsync(),

            // Application management and support.
            ApplicationContracts = await db.ApplicationContracts.AsNoTracking().ToListAsync(),
            ApplicationServiceLevels = await db.ApplicationServiceLevels.AsNoTracking().ToListAsync(),
            PortfolioAgreements = await db.PortfolioAgreements.AsNoTracking().ToListAsync(),
            ContractContacts = await db.ContractContacts.AsNoTracking().ToListAsync(),
            PriceLists = await db.PriceLists.AsNoTracking().ToListAsync(),
            PriceListEntries = await db.PriceListEntries.AsNoTracking().ToListAsync(),
            Subconsultants = await db.Subconsultants.AsNoTracking().ToListAsync(),
            Tickets = await db.Tickets.AsNoTracking().ToListAsync(),
            TicketEvents = await db.TicketEvents.AsNoTracking().ToListAsync(),
            TicketPauses = await db.TicketPauses.AsNoTracking().ToListAsync(),
            TicketAffectedApps = await db.TicketAffectedApps.AsNoTracking().ToListAsync(),
            TicketTags = await db.TicketTags.AsNoTracking().ToListAsync(),
            TicketLinks = await db.TicketLinks.AsNoTracking().ToListAsync(),
            TicketSubscriptions = await db.TicketSubscriptions.AsNoTracking().ToListAsync(),
            TextModules = await db.TextModules.AsNoTracking().ToListAsync(),
            TicketTemplates = await db.TicketTemplates.AsNoTracking().ToListAsync(),
            Macros = await db.Macros.AsNoTracking().ToListAsync(),
            TicketChecklists = await db.TicketChecklists.AsNoTracking().ToListAsync(),
            TicketChecklistItems = await db.TicketChecklistItems.AsNoTracking().ToListAsync(),
            ChecklistTemplates = await db.ChecklistTemplates.AsNoTracking().ToListAsync(),
            TicketDrafts = await db.TicketDrafts.AsNoTracking().ToListAsync(),
            TicketAttachments = await db.TicketAttachments.AsNoTracking().ToListAsync(),
            SupportAttachmentSettings = await db.SupportAttachmentSettings.AsNoTracking().ToListAsync(),
            NotificationPreferences = await db.NotificationPreferences.AsNoTracking().ToListAsync(),
            OutOfOffices = await db.OutOfOffices.AsNoTracking().ToListAsync(),
            CalendarFeeds = await db.CalendarFeeds.AsNoTracking().ToListAsync(),
            KbCategories = await db.KbCategories.AsNoTracking().ToListAsync(),
            KbAnswers = await db.KbAnswers.AsNoTracking().ToListAsync(),
            KbAnswerLinks = await db.KbAnswerLinks.AsNoTracking().ToListAsync(),
            KbAnswerTickets = await db.KbAnswerTickets.AsNoTracking().ToListAsync(),
            KbAnswerRevisions = await db.KbAnswerRevisions.AsNoTracking().ToListAsync(),
            KnowledgeSectionMoves = await db.KnowledgeSectionMoves.AsNoTracking().ToListAsync(),
            IssueTrackers = await db.IssueTrackers.AsNoTracking().ToListAsync(),
            TicketIssueLinks = await db.TicketIssueLinks.AsNoTracking().ToListAsync(),
            TicketHighlights = await db.TicketHighlights.AsNoTracking().ToListAsync(),
            TimeEntries = await db.TimeEntries.AsNoTracking().ToListAsync(),
            WorkAuthorisations = await db.WorkAuthorisations.AsNoTracking().ToListAsync(),
            AppKnowledgeProfiles = await db.AppKnowledgeProfiles.AsNoTracking().ToListAsync(),
            KnowledgeSections = await db.KnowledgeSections.AsNoTracking().ToListAsync(),
            KnowledgeRevisions = await db.KnowledgeRevisions.AsNoTracking().ToListAsync(),
            AppServiceDependencies = await db.AppServiceDependencies.AsNoTracking().ToListAsync(),
            EndOfLifeNotices = await db.EndOfLifeNotices.AsNoTracking().ToListAsync(),
            SupportMailboxes = await db.SupportMailboxes.AsNoTracking().ToListAsync(),
            CustomerEmailDomains = await db.CustomerEmailDomains.AsNoTracking().ToListAsync(),
            CustomerSupportAddresses = await db.CustomerSupportAddresses.AsNoTracking().ToListAsync(),
            MailTriageRules = await db.MailTriageRules.AsNoTracking().ToListAsync(),
            InboundMailMessages = await db.InboundMailMessages.AsNoTracking().ToListAsync(),
            TicketBridgeConnections = await db.TicketBridgeConnections.AsNoTracking().ToListAsync(),
            ExternalTicketLinks = await db.ExternalTicketLinks.AsNoTracking().ToListAsync(),
            MailSuggestions = await db.MailSuggestions.AsNoTracking().ToListAsync(),

            // Platform configuration nothing live recreates.
            ApiTokens = await db.ApiTokens.AsNoTracking().ToListAsync(),
            EgressAgents = await db.EgressAgents.AsNoTracking().ToListAsync(),
            ClusterCostRates = await db.ClusterCostRates.AsNoTracking().ToListAsync(),
            ExternalGroupMappings = await db.ExternalGroupMappings.AsNoTracking().ToListAsync(),
            RolloutPolicies = await db.RolloutPolicies.AsNoTracking().ToListAsync(),
            ClientCaBundles = await db.ClientCaBundles.AsNoTracking().ToListAsync(),
            ClientCaCertificates = await db.ClientCaCertificates.AsNoTracking().ToListAsync(),
            MeshMtlsPolicies = await db.MeshMtlsPolicies.AsNoTracking().ToListAsync(),
            OutboundMtlsCredentials = await db.OutboundMtlsCredentials.AsNoTracking().ToListAsync(),
            StalwartComponentConfigs = await db.StalwartComponentConfigs.AsNoTracking().ToListAsync(),
            StalwartMailDomains = await db.StalwartMailDomains.AsNoTracking().ToListAsync(),
            StalwartMailAccounts = await db.StalwartMailAccounts.AsNoTracking().ToListAsync(),
            RegisteredPostgresDumps = await db.RegisteredPostgresDumps.AsNoTracking().ToListAsync(),
            RabbitMQBackups = await db.RabbitMQBackups.AsNoTracking().ToListAsync(),
            KeycloakBackups = await db.KeycloakBackups.AsNoTracking().ToListAsync(),
            AlertRoutingRules = await db.AlertRoutingRules.AsNoTracking().ToListAsync(),
            OnCallSchedules = await db.OnCallSchedules.AsNoTracking().ToListAsync(),
            OnCallShifts = await db.OnCallShifts.AsNoTracking().ToListAsync(),
            SupportDuties = await db.SupportDuties.AsNoTracking().ToListAsync(),
            Dashboards = await db.Dashboards.AsNoTracking().ToListAsync(),
            RumSites = await db.RumSites.AsNoTracking().ToListAsync(),
            ServiceLevelObjectives = await db.ServiceLevelObjectives.AsNoTracking().ToListAsync(),
            SloDailyTallies = await db.SloDailyTallies.AsNoTracking().ToListAsync(),
            ErrorIssues = await db.ErrorIssues.AsNoTracking().ToListAsync(),
            FeedbackItems = await db.FeedbackItems.AsNoTracking().ToListAsync(),
            SavedLogQueries = await db.SavedLogQueries.AsNoTracking().ToListAsync(),
            SyntheticChecks = await db.SyntheticChecks.AsNoTracking().ToListAsync(),
            TelemetryAlertRules = await db.TelemetryAlertRules.AsNoTracking().ToListAsync(),
            TelemetryStorageSettings = await db.TelemetryStorageSettings.AsNoTracking().ToListAsync(),
            AdvisorDigestConfigs = await db.AdvisorDigestConfigs.AsNoTracking().ToListAsync(),
            AdvisorFindingStates = await db.AdvisorFindingStates.AsNoTracking().ToListAsync(),
            NotificationProviderConfigs = await db.NotificationProviderConfigs.AsNoTracking().ToListAsync(),
            SecretExpiryNotificationConfigs = await db.SecretExpiryNotificationConfigs.AsNoTracking().ToListAsync(),
            ClusterServers = await db.ClusterServers.AsNoTracking().ToListAsync(),
            BareMetalClusters = await db.BareMetalClusters.AsNoTracking().ToListAsync(),
            BareMetalMachines = await db.BareMetalMachines.AsNoTracking().ToListAsync(),
            EtcdSnapshots = await db.EtcdSnapshots.AsNoTracking().ToListAsync(),
            BareMetalWaitingMachines = await db.BareMetalWaitingMachines.AsNoTracking().ToListAsync(),
            BareMetalPowerSwitches = await db.BareMetalPowerSwitches.AsNoTracking().ToListAsync(),
            IdentityBindings = await db.IdentityBindings.AsNoTracking().ToListAsync(),
            ClusterBlueprints = await db.ClusterBlueprints.AsNoTracking().ToListAsync(),
            BlueprintSteps = await db.BlueprintSteps.AsNoTracking().ToListAsync(),
            BlueprintVariables = await db.BlueprintVariables.AsNoTracking().ToListAsync(),
            BlueprintVariableValues = await db.BlueprintVariableValues.AsNoTracking().ToListAsync(),
            CaTrustBundles = await db.CaTrustBundles.AsNoTracking().ToListAsync(),
            CaTrustBundleSources = await db.CaTrustBundleSources.AsNoTracking().ToListAsync(),
            CertificateDistributions = await db.CertificateDistributions.AsNoTracking().ToListAsync(),
            OpenLdapComponentConfigs = await db.OpenLdapComponentConfigs.AsNoTracking().ToListAsync(),
            OpenLdapOrganizationalUnits = await db.OpenLdapOrganizationalUnits.AsNoTracking().ToListAsync(),
            OpenLdapUsers = await db.OpenLdapUsers.AsNoTracking().ToListAsync(),
            OpenLdapGroups = await db.OpenLdapGroups.AsNoTracking().ToListAsync(),
            OpenLdapGroupMembers = await db.OpenLdapGroupMembers.AsNoTracking().ToListAsync(),
            SecretVaults = vaultRecords,
            VaultSecrets = secretRecords,
            VaultSecretVersions = versionRecords,
            DockerCredentials = credRecords,
        };

        using MemoryStream ms = new();
        await using (GZipStream gz = new(ms, CompressionLevel.Optimal, leaveOpen: true))
            await JsonSerializer.SerializeAsync(gz, bundle, JsonOptions);

        logger.LogInformation("Backup exported by {User}: {Tenants} tenants, {Secrets} secrets, {Creds} registry credentials.",
            performedBy, bundle.Tenants.Count, bundle.VaultSecrets.Count, bundle.DockerCredentials.Count);

        return ms.ToArray();
    }

    // ── Import ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Restores a backup bundle. When <paramref name="wipeExisting"/> is true,
    /// ALL existing data is deleted before the import begins (the wipe and the
    /// insert are wrapped in a single transaction so a failed import rolls back
    /// the wipe too). Designed for PostgreSQL; the TRUNCATE CASCADE syntax is
    /// Postgres-specific.
    /// </summary>
    public async Task ImportAsync(Stream bundleStream, bool wipeExisting)
    {
        // Buffer the stream so we can inspect the magic bytes without consuming them.
        // (Blazor's IBrowserFile stream is not seekable.)
        using MemoryStream ms = new();
        await bundleStream.CopyToAsync(ms);
        ms.Position = 0;

        // Gzip magic: 0x1F 0x8B. Accept plain JSON too — macOS browsers/Archive Utility
        // sometimes auto-decompress .gz downloads, leaving the user with a plain .json file.
        bool isGzip = ms.Length >= 2 && ms.ReadByte() == 0x1F && ms.ReadByte() == 0x8B;
        ms.Position = 0;

        await using Stream jsonStream = isGzip ? new GZipStream(ms, CompressionMode.Decompress) : ms;
        BackupBundle? bundle = await JsonSerializer.DeserializeAsync<BackupBundle>(jsonStream, JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize backup bundle.");

        // Older bundles restore fine: their missing lists deserialize to empty collections.
        // A newer one may carry tables this build cannot place, and half a restore is
        // worse than none.
        if (bundle.Version < 1 || bundle.Version > BackupBundle.CurrentVersion)
            throw new InvalidDataException(
                $"Unsupported backup version: {bundle.Version}. This build writes and reads "
                + $"up to version {BackupBundle.CurrentVersion}"
                + (bundle.Version > BackupBundle.CurrentVersion
                    ? " — the bundle was written by a newer EntKube."
                    : "."));

        await using ApplicationDbContext db = dbFactory.CreateDbContext();

        if (!wipeExisting && await db.Roles.AnyAsync())
            throw new InvalidOperationException(
                "The target database already contains data. " +
                "Enable \"Wipe all existing data\" to overwrite it, or restore to a fresh installation.");

        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync();

        try
        {
            if (wipeExisting)
            {
                logger.LogInformation("Wiping all existing data before restore.");
                // TRUNCATE ... CASCADE removes the listed tables and all tables that
                // transitively reference them via FK constraints, regardless of ON DELETE
                // behaviour. Three top-level tables cover the entire schema:
                //   Tenants  → every tenant-owned entity (clusters, apps, secrets, …)
                //   AspNetUsers → memberships, customer accesses, group memberships
                //   AspNetRoles → role assignments
                await db.Database.ExecuteSqlRawAsync(@"TRUNCATE ""Tenants"" CASCADE");
                await db.Database.ExecuteSqlRawAsync(@"TRUNCATE ""AspNetUsers"" CASCADE");
                await db.Database.ExecuteSqlRawAsync(@"TRUNCATE ""AspNetRoles"" CASCADE");

                // ⚠️ The three roots do NOT cover the whole schema: the helpdesk tables keep their
                // tenant as a plain column (one cascade path for SQL Server), so nothing references
                // them from Tenants and CASCADE never reaches them — knowledge-base categories,
                // notification preferences, issue trackers, dashboards… A restore then collided with
                // their leftover rows. The tables the roots miss AND the bundle restores are
                // computed and truncated too. Only those: a table the bundle leaves out on purpose
                // (the telemetry segment catalogue, which indexes objects in S3; metric rollups) is
                // not restored, so wiping it would destroy what the restore never brings back.
                foreach (string table in TablesToWipeBeyondTheRoots(db.Model))
                {
#pragma warning disable EF1002 // Table names come from the EF model, never from input.
                    await db.Database.ExecuteSqlRawAsync($"TRUNCATE \"{table}\" CASCADE");
#pragma warning restore EF1002
                }
                // NotificationProviderConfig used to need clearing here: it was global, so the
                // CASCADE above could not reach it. It now hangs off Tenants by FK, so the
                // TRUNCATE ""Tenants"" CASCADE takes it with everything else.
                db.ChangeTracker.Clear();
            }

            // Identity — insert roles and users first so FK references from
            // TenantMembership, CustomerAccess, etc. can resolve.
            await InsertBatch(db, bundle.Roles.Select(r => new IdentityRole
            {
                Id = r.Id, Name = r.Name, NormalizedName = r.NormalizedName, ConcurrencyStamp = r.ConcurrencyStamp,
            }));

            await InsertBatch(db, bundle.Users.Select(u => new ApplicationUser
            {
                Id = u.Id, UserName = u.UserName, Email = u.Email, PasswordHash = u.PasswordHash,
                EmailConfirmed = u.EmailConfirmed, NormalizedUserName = u.NormalizedUserName,
                NormalizedEmail = u.NormalizedEmail, SecurityStamp = u.SecurityStamp,
                ConcurrencyStamp = u.ConcurrencyStamp, PhoneNumber = u.PhoneNumber,
                PhoneNumberConfirmed = u.PhoneNumberConfirmed, TwoFactorEnabled = u.TwoFactorEnabled,
                LockoutEnd = u.LockoutEnd, LockoutEnabled = u.LockoutEnabled, AccessFailedCount = u.AccessFailedCount,
            }));

            await InsertBatch(db, bundle.UserRoles.Select(ur =>
                new IdentityUserRole<string> { UserId = ur.UserId, RoleId = ur.RoleId }));

            // Tenant structure — parents before children.
            await InsertEntities(db, db.Tenants, bundle.Tenants);
            PrepareTenantRolesForRestore(bundle.TenantRoles, bundle.Version);
            await InsertEntities(db, db.TenantRoles, bundle.TenantRoles);
            await InsertEntities(db, db.TenantMemberships, bundle.TenantMemberships);
            await InsertEntities(db, db.Groups, bundle.Groups);
            await InsertEntities(db, db.GroupMemberships, bundle.GroupMemberships);
            await InsertEntities(db, db.Environments, bundle.Environments);
            await InsertEntities(db, db.Customers, bundle.Customers);
            await InsertEntities(db, db.CustomerEnvironments, bundle.CustomerEnvironments);
            await InsertEntities(db, db.CustomerAccesses, bundle.CustomerAccesses);

            // Config that depends only on Tenant / Environment / Customer (no App or Cluster FKs).
            await InsertEntities(db, db.SecretExpiryNotificationConfigs, bundle.SecretExpiryNotificationConfigs);
            await InsertEntities(db, db.OnCallSchedules, bundle.OnCallSchedules);
            await InsertEntities(db, db.OnCallShifts, bundle.OnCallShifts);
            await InsertEntities(db, db.SupportDuties, bundle.SupportDuties);
            await InsertEntities(db, db.Dashboards, bundle.Dashboards);
            await InsertEntities(db, db.AdvisorDigestConfigs, bundle.AdvisorDigestConfigs);
            await InsertEntities(db, db.AdvisorFindingStates, bundle.AdvisorFindingStates);
            // Notification providers are tenant-owned, so they go in after Tenants (above).
            await InsertEntities(db, db.NotificationProviderConfigs, bundle.NotificationProviderConfigs);
            // Cluster blueprints — blueprint before its steps/variables; values reference Environments (inserted above).
            await InsertEntities(db, db.ClusterBlueprints, bundle.ClusterBlueprints);
            await InsertEntities(db, db.BlueprintSteps, bundle.BlueprintSteps);
            await InsertEntities(db, db.BlueprintVariables, bundle.BlueprintVariables);
            await InsertEntities(db, db.BlueprintVariableValues, bundle.BlueprintVariableValues);

            // Customer git credentials must exist before GitRepositories and VaultSecrets reference them.
            await InsertEntities(db, db.CustomerGitCredentials, bundle.CustomerGitCredentials);
            await InsertEntities(db, db.CustomerGitRepoPolicies, bundle.CustomerGitRepoPolicies);

            await InsertEntities(db, db.Apps, bundle.Apps);
            await InsertEntities(db, db.AppEnvironments, bundle.AppEnvironments);

            // App governance — after Apps (AppId FK).
            await InsertEntities(db, db.AppNetworkPolicies, bundle.AppNetworkPolicies);
            await InsertEntities(db, db.AppQuotas, bundle.AppQuotas);
            await InsertEntities(db, db.AppRbacPolicies, bundle.AppRbacPolicies);
            await InsertEntities(db, db.AppRbacRules, bundle.AppRbacRules);

            // Policy/scaling and connectivity that depend on App + Environment (targets of
            // clusters/databases/deployments are wired later, so only these go here).
            await InsertEntities(db, db.KyvernoPolicies, bundle.KyvernoPolicies);
            await InsertEntities(db, db.KedaScalers, bundle.KedaScalers);
            await InsertEntities(db, db.AppRoutes, bundle.AppRoutes);
            await InsertEntities(db, db.ConnectivityRules, bundle.ConnectivityRules);
            await InsertEntities(db, db.ExternalDependencies, bundle.ExternalDependencies);

            // Infrastructure — OpenStack and K8s clusters before storage links
            // (StorageLink.OpenStackConnectionId and StorageLink.ComponentId are optional
            // FKs that must exist when non-null).
            await InsertEntities(db, db.OpenStackConnections, bundle.OpenStackConnections);
            await InsertEntities(db, db.KubernetesClusters, bundle.KubernetesClusters);
            await InsertEntities(db, db.ClusterComponents, bundle.ClusterComponents);

            // Cluster-scoped config — servers, CA trust, Kafka topology, RUM sites & telemetry
            // alert rules. Kafka bindings/identity bindings that also need AppDeployments come later.
            await InsertEntities(db, db.ClusterServers, bundle.ClusterServers);
            await InsertEntities(db, db.BareMetalClusters, bundle.BareMetalClusters);
            await InsertEntities(db, db.BareMetalMachines, bundle.BareMetalMachines);
            await InsertEntities(db, db.EtcdSnapshots, bundle.EtcdSnapshots);
            await InsertEntities(db, db.BareMetalWaitingMachines, bundle.BareMetalWaitingMachines);
            await InsertEntities(db, db.BareMetalPowerSwitches, bundle.BareMetalPowerSwitches);
            await InsertEntities(db, db.CaTrustBundles, bundle.CaTrustBundles);
            await InsertEntities(db, db.CaTrustBundleSources, bundle.CaTrustBundleSources);
            await InsertEntities(db, db.KafkaClusters, bundle.KafkaClusters);
            await InsertEntities(db, db.KafkaTopics, bundle.KafkaTopics);
            await InsertEntities(db, db.KafkaUsers, bundle.KafkaUsers);
            await InsertEntities(db, db.ElasticsearchClusters, bundle.ElasticsearchClusters);
            await InsertEntities(db, db.ElasticsearchIlmPolicies, bundle.ElasticsearchIlmPolicies);
            await InsertEntities(db, db.ElasticsearchUsers, bundle.ElasticsearchUsers);
            await InsertEntities(db, db.ElasticsearchKibanaSpaces, bundle.ElasticsearchKibanaSpaces);
            await InsertEntities(db, db.ElasticsearchRemoteLinks, bundle.ElasticsearchRemoteLinks);
            await InsertEntities(db, db.ElasticsearchIngestPipelines, bundle.ElasticsearchIngestPipelines);
            await InsertEntities(db, db.ElasticsearchDataViews, bundle.ElasticsearchDataViews);
            await InsertEntities(db, db.RumSites, bundle.RumSites);
            await InsertEntities(db, db.ServiceLevelObjectives, bundle.ServiceLevelObjectives);
            await InsertEntities(db, db.SloDailyTallies, bundle.SloDailyTallies);
            await InsertEntities(db, db.ErrorIssues, bundle.ErrorIssues);
            await InsertEntities(db, db.FeedbackItems, bundle.FeedbackItems);
            await InsertEntities(db, db.SavedLogQueries, bundle.SavedLogQueries);
            await InsertEntities(db, db.SyntheticChecks, bundle.SyntheticChecks);
            await InsertEntities(db, db.TelemetryAlertRules, bundle.TelemetryAlertRules);

            // OpenLDAP — config attaches to a ClusterComponent (inserted above); then OUs,
            // users, groups, and group memberships (which reference both groups and users).
            await InsertEntities(db, db.OpenLdapComponentConfigs, bundle.OpenLdapComponentConfigs);
            await InsertEntities(db, db.OpenLdapOrganizationalUnits, bundle.OpenLdapOrganizationalUnits);
            await InsertEntities(db, db.OpenLdapUsers, bundle.OpenLdapUsers);
            await InsertEntities(db, db.OpenLdapGroups, bundle.OpenLdapGroups);
            await InsertEntities(db, db.OpenLdapGroupMembers, bundle.OpenLdapGroupMembers);

            // Git repos, redis, and VPN depend on clusters/credentials already inserted above.
            await InsertEntities(db, db.GitKnownHosts, bundle.GitKnownHosts);

            // Null out CustomerGitCredentialId on repos not covered by this bundle (older exports).
            var bundledCredIds = bundle.CustomerGitCredentials.Select(c => c.Id).ToHashSet();
            foreach (var r in bundle.GitRepositories.Where(r => r.CustomerGitCredentialId.HasValue && !bundledCredIds.Contains(r.CustomerGitCredentialId!.Value)))
                r.CustomerGitCredentialId = null;
            await InsertEntities(db, db.GitRepositories, bundle.GitRepositories);

            await InsertEntities(db, db.RedisClusters, bundle.RedisClusters);
            await InsertEntities(db, db.VpnTunnels, bundle.VpnTunnels);
            await InsertEntities(db, db.VpnLocalEndpoints, bundle.VpnLocalEndpoints);
            await InsertEntities(db, db.VpnRemoteEndpoints, bundle.VpnRemoteEndpoints);

            await InsertEntities(db, db.ExternalRoutes, bundle.ExternalRoutes);
            await InsertEntities(db, db.StorageLinks, bundle.StorageLinks);

            // Allowances/settings that reference Redis clusters and storage links (both inserted above).
            await InsertEntities(db, db.AppAllowedCaches, bundle.AppAllowedCaches);
            await InsertEntities(db, db.AppAllowedStorages, bundle.AppAllowedStorages);
            await InsertEntities(db, db.TelemetryStorageSettings, bundle.TelemetryStorageSettings);

            // Build sets of IDs that are actually present in this bundle so we can null out
            // dangling FK references that arise from older bundles or deleted source records.
            var bundledRepoIds       = bundle.GitRepositories.Select(r => r.Id).ToHashSet();
            var bundledRedisIds      = bundle.RedisClusters.Select(r => r.Id).ToHashSet();
            var bundledVpnEndIds     = bundle.VpnRemoteEndpoints.Select(e => e.Id).ToHashSet();
            var bundledKafkaIds      = bundle.KafkaClusters.Select(k => k.Id).ToHashSet();
            var bundledClusterIds    = bundle.KubernetesClusters.Select(c => c.Id).ToHashSet();
            var bundledEnvIds        = bundle.Environments.Select(e => e.Id).ToHashSet();
            var bundledMailboxIds    = bundle.SupportMailboxes.Select(m => m.Id).ToHashSet();
            var bundledTrackerIds    = bundle.IssueTrackers.Select(t => t.Id).ToHashSet();

            foreach (var d in bundle.AppDeployments)
            {
                if (d.GitRepositoryId.HasValue && !bundledRepoIds.Contains(d.GitRepositoryId.Value))
                    d.GitRepositoryId = null;
            }

            // Deployments — apps and clusters must exist first (RESTRICT FKs).
            await InsertEntities(db, db.AppDeployments, bundle.AppDeployments);
            await InsertEntities(db, db.DeploymentManifests, bundle.DeploymentManifests);

            // After AppDeployments: an audit event may name one, and the FK cascades.
            await InsertEntities(db, db.AuditEvents, bundle.AuditEvents);
            await InsertEntities(db, db.StorageBindings, bundle.StorageBindings);

            // Routes/ports/bindings that reference AppDeployments (and AppRoutes/KafkaUsers inserted earlier).
            await InsertEntities(db, db.AppDeploymentRoutes, bundle.AppDeploymentRoutes);
            await InsertEntities(db, db.AppL4Routes, bundle.AppL4Routes);
            await InsertEntities(db, db.VmRoutes, bundle.VmRoutes);   // after Tenants and KubernetesClusters
            await InsertEntities(db, db.AppServicePorts, bundle.AppServicePorts);
            await InsertEntities(db, db.KafkaBindings, bundle.KafkaBindings);
            await InsertEntities(db, db.ElasticsearchBindings, bundle.ElasticsearchBindings);

            // Cache bindings — after AppDeployments and RedisClusters (both non-null FKs).
            await InsertEntities(db, db.CacheBindings, bundle.CacheBindings);

            // Databases — after storage links and k8s clusters.
            await InsertEntities(db, db.RegisteredPostgresInstances, bundle.RegisteredPostgresInstances);
            await InsertEntities(db, db.RegisteredPostgresDatabases, bundle.RegisteredPostgresDatabases);
            await InsertEntities(db, db.CnpgClusters, bundle.CnpgClusters);
            await InsertEntities(db, db.CnpgDatabases, bundle.CnpgDatabases);
            await InsertEntities(db, db.MongoClusters, bundle.MongoClusters);
            await InsertEntities(db, db.MongoDatabases, bundle.MongoDatabases);
            await InsertEntities(db, db.RabbitMQClusters, bundle.RabbitMQClusters);
            await InsertEntities(db, db.DatabaseBindings, bundle.DatabaseBindings);
            await InsertEntities(db, db.MessagingBindings, bundle.MessagingBindings);

            // App→database allowances reference CNPG / Mongo / registered-Postgres databases (all above).
            await InsertEntities(db, db.AppAllowedDatabases, bundle.AppAllowedDatabases);

            // Identity/Auth providers — after cluster components and databases.
            await InsertEntities(db, db.KeycloakComponentConfigs, bundle.KeycloakComponentConfigs);
            await InsertEntities(db, db.KeycloakThemes, bundle.KeycloakThemes);
            await InsertEntities(db, db.KeycloakRealms, bundle.KeycloakRealms);

            // Identity bindings link a Keycloak realm to an app deployment (both inserted above).
            await InsertEntities(db, db.IdentityBindings, bundle.IdentityBindings);

            // Container registry.
            await InsertEntities(db, db.HarborComponentConfigs, bundle.HarborComponentConfigs);
            await InsertEntities(db, db.HarborProjects, bundle.HarborProjects);

            // Operations.
            await InsertEntities(db, db.NotificationChannels, bundle.NotificationChannels);
            await InsertEntities(db, db.SlaTargets, bundle.SlaTargets);
            await InsertEntities(db, db.MaintenanceWindows, bundle.MaintenanceWindows);

            // Alert routing references NotificationChannels + KubernetesClusters (both inserted above).
            await InsertEntities(db, db.AlertRoutingRules, bundle.AlertRoutingRules);

            // Application management and support. Ordered by what points at what: the
            // annexes before the work booked against them, the mailbox before the
            // messages, a ticket before its events and the time logged on it.
            await InsertEntities(db, db.ApplicationContracts, bundle.ApplicationContracts);
            await InsertEntities(db, db.ApplicationServiceLevels, bundle.ApplicationServiceLevels);
            await InsertEntities(db, db.PortfolioAgreements, bundle.PortfolioAgreements);
            await InsertEntities(db, db.ContractContacts, bundle.ContractContacts);
            await InsertEntities(db, db.PriceLists, bundle.PriceLists);
            await InsertEntities(db, db.PriceListEntries, bundle.PriceListEntries);
            await InsertEntities(db, db.Subconsultants, bundle.Subconsultants);
            await InsertEntities(db, db.Tickets, bundle.Tickets);
            await InsertEntities(db, db.TicketEvents, bundle.TicketEvents);
            await InsertEntities(db, db.TicketPauses, bundle.TicketPauses);
            await InsertEntities(db, db.TicketAffectedApps, bundle.TicketAffectedApps);
            await InsertEntities(db, db.TicketTags, bundle.TicketTags);
            await InsertEntities(db, db.TicketLinks, bundle.TicketLinks);
            await InsertEntities(db, db.TicketSubscriptions, bundle.TicketSubscriptions);
            await InsertEntities(db, db.TextModules, bundle.TextModules);
            await InsertEntities(db, db.TicketTemplates, bundle.TicketTemplates);
            await InsertEntities(db, db.Macros, bundle.Macros);
            await InsertEntities(db, db.TicketChecklists, bundle.TicketChecklists);
            await InsertEntities(db, db.TicketChecklistItems, bundle.TicketChecklistItems);
            await InsertEntities(db, db.ChecklistTemplates, bundle.ChecklistTemplates);
            await InsertEntities(db, db.TicketDrafts, bundle.TicketDrafts);
            await InsertEntities(db, db.TicketAttachments, bundle.TicketAttachments);
            await InsertEntities(db, db.SupportAttachmentSettings, bundle.SupportAttachmentSettings);
            await InsertEntities(db, db.NotificationPreferences, bundle.NotificationPreferences);
            await InsertEntities(db, db.OutOfOffices, bundle.OutOfOffices);
            await InsertEntities(db, db.CalendarFeeds, bundle.CalendarFeeds);
            // Parents before children: a category's parent must exist when it is inserted.
            await InsertEntities(db, db.KbCategories, KbCategoriesParentsFirst(bundle.KbCategories));
            await InsertEntities(db, db.KbAnswers, bundle.KbAnswers);
            await InsertEntities(db, db.KbAnswerRevisions, bundle.KbAnswerRevisions);
            // The move ledger MUST travel: without it a restored database would move its sections
            // again and bring back answers people had deleted.
            await InsertEntities(db, db.KnowledgeSectionMoves, bundle.KnowledgeSectionMoves);
            await InsertEntities(db, db.KbAnswerLinks, bundle.KbAnswerLinks);
            await InsertEntities(db, db.IssueTrackers, bundle.IssueTrackers);
            await InsertEntities(db, db.TicketIssueLinks, bundle.TicketIssueLinks);
            await InsertEntities(db, db.TicketHighlights, bundle.TicketHighlights);
            await InsertEntities(db, db.KbAnswerTickets, bundle.KbAnswerTickets);
            await InsertEntities(db, db.TimeEntries, bundle.TimeEntries);
            await InsertEntities(db, db.WorkAuthorisations, bundle.WorkAuthorisations);
            await InsertEntities(db, db.AppKnowledgeProfiles, bundle.AppKnowledgeProfiles);
            await InsertEntities(db, db.KnowledgeSections, bundle.KnowledgeSections);
            await InsertEntities(db, db.KnowledgeRevisions, bundle.KnowledgeRevisions);
            await InsertEntities(db, db.AppServiceDependencies, bundle.AppServiceDependencies);
            await InsertEntities(db, db.EndOfLifeNotices, bundle.EndOfLifeNotices);
            await InsertEntities(db, db.SupportMailboxes, bundle.SupportMailboxes);
            await InsertEntities(db, db.CustomerEmailDomains, bundle.CustomerEmailDomains);
            await InsertEntities(db, db.CustomerSupportAddresses, bundle.CustomerSupportAddresses);
            await InsertEntities(db, db.MailTriageRules, bundle.MailTriageRules);
            await InsertEntities(db, db.InboundMailMessages, bundle.InboundMailMessages);
            await InsertEntities(db, db.MailSuggestions, bundle.MailSuggestions);
            await InsertEntities(db, db.TicketBridgeConnections, bundle.TicketBridgeConnections);
            // After the connections and the tickets both: a link points at each.
            await InsertEntities(db, db.ExternalTicketLinks, bundle.ExternalTicketLinks);

            // Platform configuration. Everything these point at — tenants and their roles,
            // clusters and components, apps and deployments, storage links, the Postgres
            // and RabbitMQ and Keycloak objects — is already in by this point.
            await InsertEntities(db, db.ApiTokens, bundle.ApiTokens);
            await InsertEntities(db, db.EgressAgents, bundle.EgressAgents);
            await InsertEntities(db, db.ClusterCostRates, bundle.ClusterCostRates);
            await InsertEntities(db, db.ExternalGroupMappings, bundle.ExternalGroupMappings);
            await InsertEntities(db, db.RolloutPolicies, bundle.RolloutPolicies);
            await InsertEntities(db, db.ClientCaBundles, bundle.ClientCaBundles);
            await InsertEntities(db, db.ClientCaCertificates, bundle.ClientCaCertificates);
            await InsertEntities(db, db.MeshMtlsPolicies, bundle.MeshMtlsPolicies);
            await InsertEntities(db, db.OutboundMtlsCredentials, bundle.OutboundMtlsCredentials);
            await InsertEntities(db, db.StalwartComponentConfigs, bundle.StalwartComponentConfigs);
            await InsertEntities(db, db.StalwartMailDomains, bundle.StalwartMailDomains);
            await InsertEntities(db, db.StalwartMailAccounts, bundle.StalwartMailAccounts);
            await InsertEntities(db, db.RegisteredPostgresDumps, bundle.RegisteredPostgresDumps);
            await InsertEntities(db, db.RabbitMQBackups, bundle.RabbitMQBackups);
            await InsertEntities(db, db.KeycloakBackups, bundle.KeycloakBackups);

            // Null out VaultSecret FKs that point to entities not present in this bundle
            // (backwards-compatible with bundles exported before these entity types were added).
            for (int i = 0; i < bundle.VaultSecrets.Count; i++)
            {
                VaultSecretRecord sr = bundle.VaultSecrets[i];
                if (sr.GitRepositoryId.HasValue       && !bundledRepoIds.Contains(sr.GitRepositoryId.Value))
                    sr = sr with { GitRepositoryId = null };
                if (sr.RedisClusterId.HasValue         && !bundledRedisIds.Contains(sr.RedisClusterId.Value))
                    sr = sr with { RedisClusterId = null };
                if (sr.VpnRemoteEndpointId.HasValue    && !bundledVpnEndIds.Contains(sr.VpnRemoteEndpointId.Value))
                    sr = sr with { VpnRemoteEndpointId = null };
                if (sr.CustomerGitCredentialId.HasValue && !bundledCredIds.Contains(sr.CustomerGitCredentialId.Value))
                    sr = sr with { CustomerGitCredentialId = null };
                if (sr.KafkaClusterId.HasValue        && !bundledKafkaIds.Contains(sr.KafkaClusterId.Value))
                    sr = sr with { KafkaClusterId = null };
                if (sr.OwnerClusterId.HasValue        && !bundledClusterIds.Contains(sr.OwnerClusterId.Value))
                    sr = sr with { OwnerClusterId = null };
                if (sr.EnvironmentId.HasValue         && !bundledEnvIds.Contains(sr.EnvironmentId.Value))
                    sr = sr with { EnvironmentId = null };
                if (sr.SupportMailboxId.HasValue      && !bundledMailboxIds.Contains(sr.SupportMailboxId.Value))
                    sr = sr with { SupportMailboxId = null };
                if (sr.IssueTrackerId.HasValue        && !bundledTrackerIds.Contains(sr.IssueTrackerId.Value))
                    sr = sr with { IssueTrackerId = null };
                bundle.VaultSecrets[i] = sr;
            }

            // Secrets — generate a fresh DEK for every vault and re-encrypt all
            // secrets with it. The new DEK is sealed with the new server's root key.
            Dictionary<Guid, byte[]> newDekByVaultId = [];

            foreach (VaultRecord vr in bundle.SecretVaults)
            {
                byte[] dek = encryption.GenerateDataKey();
                (byte[] encKey, byte[] nonce) = encryption.SealDataKey(dek);
                newDekByVaultId[vr.Id] = dek;
                db.SecretVaults.Add(new SecretVault
                {
                    Id = vr.Id, TenantId = vr.TenantId,
                    EncryptedDataKey = encKey, Nonce = nonce,
                    CreatedAt = vr.CreatedAt,
                });
            }
            if (bundle.SecretVaults.Count > 0)
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }

            foreach (VaultSecretRecord sr in bundle.VaultSecrets)
            {
                if (!newDekByVaultId.TryGetValue(sr.VaultId, out byte[]? dek))
                {
                    logger.LogWarning("VaultSecret {Id} vault {VaultId} not in bundle — skipping.", sr.Id, sr.VaultId);
                    continue;
                }
                (byte[] ciphertext, byte[] sNonce) = encryption.Encrypt(dek, sr.PlaintextValue);
                db.VaultSecrets.Add(new VaultSecret
                {
                    Id = sr.Id, VaultId = sr.VaultId, Name = sr.Name,
                    EncryptedValue = ciphertext, Nonce = sNonce,
                    AppId = sr.AppId, ComponentId = sr.ComponentId, StorageLinkId = sr.StorageLinkId,
                    OpenStackConnectionId = sr.OpenStackConnectionId, CnpgClusterId = sr.CnpgClusterId,
                    CnpgDatabaseId = sr.CnpgDatabaseId, MongoDatabaseId = sr.MongoDatabaseId,
                    MongoClusterId = sr.MongoClusterId, RegisteredPostgresDatabaseId = sr.RegisteredPostgresDatabaseId,
                    RabbitMQClusterId = sr.RabbitMQClusterId,
                    RedisClusterId = sr.RedisClusterId,
                    VpnRemoteEndpointId = sr.VpnRemoteEndpointId,
                    GitRepositoryId = sr.GitRepositoryId,
                    CustomerGitCredentialId = sr.CustomerGitCredentialId,
                    KafkaClusterId = sr.KafkaClusterId,
                    OwnerClusterId = sr.OwnerClusterId,
                    EnvironmentId = sr.EnvironmentId,
                    SupportMailboxId = sr.SupportMailboxId,
                    IssueTrackerId = sr.IssueTrackerId,
                    // A bundle from before these were carried says Opaque here, which is
                    // what the restore assumed anyway — so an older bundle is no worse off.
                    SecretType = sr.SecretType,
                    SyncToKubernetes = sr.SyncToKubernetes, KubernetesClusterId = sr.KubernetesClusterId,
                    KubernetesSecretName = sr.KubernetesSecretName, KubernetesNamespace = sr.KubernetesNamespace,
                    CreatedAt = sr.CreatedAt, UpdatedAt = sr.UpdatedAt,
                });
            }
            if (bundle.VaultSecrets.Count > 0)
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }

            // Secret version history — re-encrypt each historical value with the destination
            // vault's fresh DEK, resolving the vault via the parent secret (recorded above).
            Dictionary<Guid, Guid> vaultIdBySecretId = bundle.VaultSecrets.ToDictionary(s => s.Id, s => s.VaultId);

            // ⭐ A bundle can carry two rows with the same (SecretId, VersionNumber), and the
            // destination now refuses them.
            //
            // `ArchiveVersionAsync` allocated version numbers as MAX + 1 with no uniqueness behind
            // it, so any installation that ever had two writers archive the same secret at once
            // recorded one change as two "version 4" rows. The unique index added alongside this
            // repairs that going forward and renumbers what is already there — but a BUNDLE
            // captured BEFORE the repair still holds the duplicates, and this method writes
            // VersionNumber straight through. Restoring such a bundle would fail at
            // SaveChangesAsync, and it would fail on exactly the installations the repair exists
            // for.
            //
            // ⚠️ Only secrets that actually collide are renumbered, matching what the migration
            // does. A pruned history is legitimately non-dense — ten versions are kept, so an old
            // secret's rows may be numbered 7 and 8 — and renumbering those to 1 and 2 would
            // rewrite a correct history to make it look tidier.
            HashSet<Guid> collidingSecrets =
            [
                .. bundle.VaultSecretVersions
                    .GroupBy(v => v.SecretId)
                    .Where(g => g.Select(v => v.VersionNumber).Distinct().Count() != g.Count())
                    .Select(g => g.Key)
            ];

            Dictionary<Guid, int> renumbered = [];

            foreach (Guid secretId in collidingSecrets)
            {
                int next = 1;

                // Creation order, with the id as the tiebreak, so the restored history reads in
                // the order it happened — the same ordering the migration's ROW_NUMBER uses.
                foreach (VaultSecretVersionRecord v in bundle.VaultSecretVersions
                             .Where(v => v.SecretId == secretId)
                             .OrderBy(v => v.CreatedAt)
                             .ThenBy(v => v.Id))
                {
                    renumbered[v.Id] = next++;
                }
            }

            if (collidingSecrets.Count > 0)
            {
                logger.LogWarning(
                    "{Count} secret(s) in this bundle carry duplicate version numbers — a bundle "
                    + "taken before the uniqueness repair. Their history is renumbered in creation "
                    + "order on restore; no value is lost.",
                    collidingSecrets.Count);
            }

            foreach (VaultSecretVersionRecord vr in bundle.VaultSecretVersions)
            {
                if (!vaultIdBySecretId.TryGetValue(vr.SecretId, out Guid vaultId) ||
                    !newDekByVaultId.TryGetValue(vaultId, out byte[]? dek))
                {
                    logger.LogWarning("VaultSecretVersion {Id} secret {SecretId} not in bundle — skipping.", vr.Id, vr.SecretId);
                    continue;
                }
                (byte[] ciphertext, byte[] vNonce) = encryption.Encrypt(dek, vr.PlaintextValue);
                db.VaultSecretVersions.Add(new VaultSecretVersion
                {
                    Id = vr.Id,
                    SecretId = vr.SecretId,
                    VersionNumber = renumbered.TryGetValue(vr.Id, out int fixedNumber)
                        ? fixedNumber
                        : vr.VersionNumber,
                    EncryptedValue = ciphertext, Nonce = vNonce,
                    CreatedBy = vr.CreatedBy, CreatedAt = vr.CreatedAt,
                });
            }
            if (bundle.VaultSecretVersions.Count > 0)
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }

            // Certificate distributions reference a VaultSecret (source cert) — insert after secrets exist.
            await InsertEntities(db, db.CertificateDistributions, bundle.CertificateDistributions);

            foreach (DockerCredentialRecord cr in bundle.DockerCredentials)
            {
                if (!newDekByVaultId.TryGetValue(cr.VaultId, out byte[]? dek))
                {
                    logger.LogWarning("DockerCredential {Id} vault {VaultId} not in bundle — skipping.", cr.Id, cr.VaultId);
                    continue;
                }
                (byte[] encPassword, byte[] pwNonce) = encryption.Encrypt(dek, cr.PlaintextPassword);
                db.DockerRegistryCredentials.Add(new DockerRegistryCredential
                {
                    Id = cr.Id, VaultId = cr.VaultId, Name = cr.Name, RegistryType = cr.RegistryType,
                    Server = cr.Server, Username = cr.Username,
                    EncryptedPassword = encPassword, PasswordNonce = pwNonce,
                    Email = cr.Email, AppId = cr.AppId, KubernetesClusterId = cr.KubernetesClusterId,
                    KubernetesSecretName = cr.KubernetesSecretName, KubernetesNamespace = cr.KubernetesNamespace,
                    CreatedAt = cr.CreatedAt, UpdatedAt = cr.UpdatedAt,
                });
            }
            if (bundle.DockerCredentials.Count > 0)
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }

            await tx.CommitAsync();

            // Roles from an older bundle are carried across to the permission rules this build
            // enforces now, not at the next start: until then their members would have no support
            // or customer pages at all.
            await TenantRoleService.CarryRolesAcrossAsync(db);

            logger.LogInformation(
                "Restore completed: {Tenants} tenants, {Apps} apps, {Secrets} secrets, {Clusters} clusters.",
                bundle.Tenants.Count, bundle.Apps.Count, bundle.VaultSecrets.Count, bundle.KubernetesClusters.Count);
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static async Task InsertEntities<T>(ApplicationDbContext db, DbSet<T> set, List<T> items)
        where T : class
    {
        if (items.Count == 0) return;
        // Clear navigations so EF Core only inserts the scalar/FK columns.
        // Navigations are null or empty after deserialization (no Include was used
        // on export), so this mainly prevents EF from trying to chase them.
        foreach (T item in items)
            set.Add(item);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private async Task InsertBatch<T>(ApplicationDbContext db, IEnumerable<T> items)
        where T : class
    {
        List<T> list = items.ToList();
        if (list.Count == 0) return;
        db.Set<T>().AddRange(list);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>Knowledge-base categories ordered so every parent comes before its children.</summary>
    private static List<KbCategory> KbCategoriesParentsFirst(List<KbCategory> all)
    {
        List<KbCategory> ordered = [];
        HashSet<Guid> placed = [];
        List<KbCategory> left = [.. all];

        while (left.Count > 0)
        {
            List<KbCategory> ready = [.. left.Where(c => c.ParentId is null || placed.Contains(c.ParentId.Value) || all.All(p => p.Id != c.ParentId))];

            if (ready.Count == 0)
            {
                // A cycle cannot be saved by the service; if a bundle has one, keep the rest.
                ordered.AddRange(left);
                break;
            }

            ordered.AddRange(ready);
            placed.UnionWith(ready.Select(c => c.Id));
            left.RemoveAll(ready.Contains);
        }

        return ordered;
    }

    /// <summary>
    /// What a wipe truncates besides the three roots: the tables the roots miss that the bundle
    /// restores — so the restore cannot collide with leftovers, and nothing it does not bring back
    /// is destroyed.
    /// </summary>
    public static List<string> TablesToWipeBeyondTheRoots(Microsoft.EntityFrameworkCore.Metadata.IModel model)
    {
        HashSet<Type> bundled = [.. typeof(BackupBundle).GetProperties()
            .Select(p => p.PropertyType)
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            .Select(t => t.GetGenericArguments()[0])];

        HashSet<string> restored = [.. model.GetEntityTypes()
            .Where(t => bundled.Contains(t.ClrType) && t.GetTableName() is not null)
            .Select(t => t.GetTableName()!)];

        return [.. TablesTheRootsMiss(model).Where(restored.Contains)];
    }

    /// <summary>
    /// The tables a <c>TRUNCATE … CASCADE</c> of Tenants, AspNetUsers and AspNetRoles leaves behind:
    /// those with no chain of foreign keys up to one of them. Postgres follows every foreign key
    /// whatever its ON DELETE rule, so reachability is all that counts.
    /// </summary>
    public static List<string> TablesTheRootsMiss(Microsoft.EntityFrameworkCore.Metadata.IModel model)
    {
        HashSet<string> roots = ["Tenants", "AspNetUsers", "AspNetRoles"];
        Dictionary<Microsoft.EntityFrameworkCore.Metadata.IEntityType, bool> reaches = [];

        bool Reaches(Microsoft.EntityFrameworkCore.Metadata.IEntityType type, HashSet<Microsoft.EntityFrameworkCore.Metadata.IEntityType> seen)
        {
            if (reaches.TryGetValue(type, out bool known))
            {
                return known;
            }

            if (type.GetTableName() is string name && roots.Contains(name))
            {
                return reaches[type] = true;
            }

            if (!seen.Add(type))
            {
                return false;
            }

            bool any = type.GetForeignKeys().Any(fk => Reaches(fk.PrincipalEntityType, seen));
            reaches[type] = any;
            return any;
        }

        return [.. model.GetEntityTypes()
            .Where(t => !t.IsOwned() && t.FindPrimaryKey() is not null && t.GetTableName() is not null && t.GetViewName() is null)
            .Where(t => !Reaches(t, []))
            .Select(t => t.GetTableName()!)
            .Distinct()
            .Order()];
    }

    /// <summary>
    /// The first bundle version whose tenant roles say which permission rules they were written
    /// for. Older bundles predate enforced permissions.
    /// </summary>
    public const int FirstVersionWithPermissionSchema = 23;

    /// <summary>
    /// Roles from a bundle written before permissions were enforced carry no schema, so they would
    /// read as already carried across and their members would lose the support access they had.
    /// Marking them as the old version lets the next start carry them across like any other.
    /// </summary>
    public static void PrepareTenantRolesForRestore(IEnumerable<TenantRole> roles, int bundleVersion)
    {
        if (bundleVersion >= FirstVersionWithPermissionSchema)
        {
            return;
        }

        foreach (TenantRole role in roles)
        {
            role.PermissionSchema = 0;
        }
    }
}
