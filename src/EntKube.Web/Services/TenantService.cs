using EntKube.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Provides CRUD operations for tenants and their directly-owned children
/// (environments, customers, groups, clusters). Each method tells a simple
/// story: load, validate, persist, return.
/// </summary>
public class TenantService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    VaultService vault,
    EntKube.Contracts.Catalog.ICatalogApi catalog)
{
    // --- Tenant CRUD ---

    public async Task<List<Tenant>> GetAllTenantsAsync(CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Tenants.OrderBy(t => t.Name).ToListAsync(ct);
    }

    public async Task<Tenant?> GetTenantBySlugAsync(string slug, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Tenants.FirstOrDefaultAsync(t => t.Slug == slug, ct);
    }

    public async Task<Tenant> CreateTenantAsync(string name, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // The slug is auto-generated from the name — users shouldn't have to think about URL encoding.
        // We take the name, lowercase it, replace spaces and special chars with hyphens,
        // collapse runs of hyphens, and trim leading/trailing hyphens.

        string slug = GenerateSlug(name);

        Guid tenantId = Guid.NewGuid();
        Tenant tenant = new() { Id = tenantId, Name = name, Slug = slug };
        db.Tenants.Add(tenant);

        // Seed the default roles so members can be added straight away, each granted what its
        // name promises: Administrator everything, Member the daily work, Viewer a look at it.
        db.TenantRoles.AddRange(PermissionCatalog.DefaultRolesFor(tenantId));

        await db.SaveChangesAsync(ct);
        return tenant;
    }

    /// <summary>
    /// Converts a human-friendly name into a URL-safe slug.
    /// "Acme Corp!" → "acme-corp", "My Cool Tenant" → "my-cool-tenant"
    /// </summary>
    public static string GenerateSlug(string name)
    {
        string slug = name.ToLowerInvariant();

        // Replace any character that isn't a letter, digit, or hyphen with a hyphen.
        char[] chars = new char[slug.Length];

        for (int i = 0; i < slug.Length; i++)
        {
            char c = slug[i];
            chars[i] = char.IsLetterOrDigit(c) ? c : '-';
        }

        slug = new string(chars);

        // Collapse multiple consecutive hyphens into one.
        while (slug.Contains("--"))
        {
            slug = slug.Replace("--", "-");
        }

        // Trim leading/trailing hyphens.
        return slug.Trim('-');
    }

    public async Task<Tenant?> UpdateTenantAsync(Guid id, string name, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Tenant? tenant = await db.Tenants.FindAsync([id], ct);

        if (tenant is null)
        {
            return null;
        }

        tenant.Name = name;
        tenant.Slug = GenerateSlug(name);
        await db.SaveChangesAsync(ct);
        return tenant;
    }

    /// <summary>
    /// Removes a tenant and every app-side record tied to it — environments, customers,
    /// apps and their deployments, registered clusters and components, vault secrets
    /// (including kubeconfigs), blueprints, incidents, telemetry segments, dashboards, and
    /// all the rest.
    ///
    /// This is a PURE APP-DATABASE purge and never touches the tenant's real infrastructure:
    /// no Helm uninstall, no kubectl, no vault→cluster sync. Deleting a stored kubeconfig or
    /// secret row only makes EntKube forget it locally; the workloads keep running untouched.
    /// (All cluster-touching flows — ComponentLifecycleService uninstall, route/secret sync —
    /// are UI-triggered and decoupled from row deletion, so simply not calling them is enough.)
    ///
    /// A naive <c>Tenants.Remove()</c> that leans on cascade is NOT sufficient:
    ///   1. Many FKs are Restrict (Environment/Cluster/Role back-references,
    ///      ConnectivityRule.PeerApp) and would throw an FK violation on any non-trivial tenant.
    ///   2. A few telemetry/dashboard tables carry a TenantId with no FK to Tenant, so cascade
    ///      never reaches them and would leave them orphaned.
    /// So we delete child→parent in one transaction, clearing the Restrict boundaries and the
    /// FK-less orphans first, then let the tenant cascade sweep everything that remains.
    /// </summary>
    public async Task<bool> DeleteTenantAsync(Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        if (!await db.Tenants.AnyAsync(t => t.Id == id, ct))
        {
            return false;
        }

        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct);

        // 1. Orphan tables — a TenantId column with no FK to Tenant, so cascade never reaches
        //    them. Purge explicitly. Keep this list in sync with any new tenant-keyed table
        //    that deliberately opts out of a Tenant FK (see the telemetry/dashboard entities).
        // Feedback has no foreign key to its site, so losing the site would not take it along.
        // Screenshots go with their items by cascade.
        await db.FeedbackItems.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.SavedLogQueries.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        // Their results go by cascade. A check holds no foreign key to its tenant or cluster.
        await db.SyntheticChecks.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.ErrorIssues.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.ErrorScanCursors.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        // Tallies go with their objective by cascade.
        await db.ServiceLevelObjectives.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.RumSites.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TelemetrySegments.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TelemetryStorageSettings.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TelemetryAlertRules.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);
        await db.Dashboards.Where(x => x.TenantId == id).ExecuteDeleteAsync(ct);

        // 2. Restrict-FK boundaries, cleared child→parent so the final tenant cascade can drop
        //    Environments / Clusters / Roles without tripping a NO ACTION constraint.

        // Connectivity rules that reference a tenant app as a peer (PeerApp is Restrict). Rules
        // an app owns cascade with it; these cross-references must go first.
        await db.ConnectivityRules.Where(r => r.PeerApp!.Customer.TenantId == id).ExecuteDeleteAsync(ct);
        // The knowledge base BEFORE the apps: an application's answers hold their app by a Restrict
        // key (phase 11). Answers before categories (Restrict), and categories leaf-first via
        // clearing parents. Their links first: a related-answer link's second side does not cascade.
        await db.KbAnswerLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);
        await db.KbAnswerTickets.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);
        await db.KbAnswerRevisions.Where(r => r.TenantId == id).ExecuteDeleteAsync(ct);
        await db.KbAnswers.Where(a => a.TenantId == id).ExecuteDeleteAsync(ct);
        await db.KbCategories.Where(c => c.TenantId == id).ExecuteUpdateAsync(u => u.SetProperty(c => c.ParentId, (Guid?)null), ct);
        await db.KbCategories.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        await db.KnowledgeSectionMoves.Where(m => m.TenantId == id).ExecuteDeleteAsync(ct);
        // Apps → cascades deployments and every app-scoped child that Restrict-refs Env/Cluster.
        await db.Apps.Where(a => a.Customer.TenantId == id).ExecuteDeleteAsync(ct);
        // VPN tunnels → cascades local endpoints that Restrict-ref Cluster.
        await db.VpnTunnels.Where(v => v.TenantId == id).ExecuteDeleteAsync(ct);
        // Kyverno policies Restrict-ref Environment.
        await db.KyvernoPolicies.Where(k => k.TenantId == id).ExecuteDeleteAsync(ct);
        // Ticket links: the far end is NO ACTION (SQL Server will not take two cascade paths
        // into one table), so they go before the customers whose tickets they join.
        await db.TicketLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);
        // Drafts carry the tenant as a column (a second cascade path is one SQL Server refuses);
        // note drafts would go with their tickets, but new-ticket drafts have no ticket.
        await db.TicketDrafts.Where(d => d.TenantId == id).ExecuteDeleteAsync(ct);
        // Attachment rows and the storage choice, likewise columns. The objects in the bucket are
        // the tenant's own storage and are left there, as every other purge leaves infrastructure.
        await db.TicketAttachments.Where(a => a.TenantId == id).ExecuteDeleteAsync(ct);
        await db.SupportAttachmentSettings.Where(s => s.TenantId == id).ExecuteDeleteAsync(ct);
        // Phase 4's tables carry the tenant as a column too.
        await db.UserNotifications.Where(n => n.TenantId == id).ExecuteDeleteAsync(ct);
        await db.NotificationPreferences.Where(p => p.TenantId == id).ExecuteDeleteAsync(ct);
        await db.NotificationCursors.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        await db.OutOfOffices.Where(o => o.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TicketPresences.Where(p => p.TenantId == id).ExecuteDeleteAsync(ct);
        await db.CalendarFeeds.Where(f => f.TenantId == id).ExecuteDeleteAsync(ct);
        // Phase 6: highlights and issue links (their tickets cascade them too), then the trackers,
        // which take their vaulted tokens with them.
        await db.TicketHighlights.Where(h => h.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TicketIssueLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);
        await db.IssueTrackers.Where(t => t.TenantId == id).ExecuteDeleteAsync(ct);
        // Customers → cascades git creds/policies and environment memberships that
        // Restrict-ref Environment.
        await db.Customers.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        // Clusters → cascades components, routes, incidents, managed DB clusters, and the
        // encrypted kubeconfig secrets. Nothing Restrict-refs Cluster any more at this point.
        await db.KubernetesClusters.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        // Memberships Restrict-ref Role; clear before the roles cascade with the tenant.
        await db.TenantMemberships.Where(m => m.TenantId == id).ExecuteDeleteAsync(ct);

        // 3. The tenant itself. Cascade now safely sweeps environments, roles, groups, the
        //    vault + remaining shared secrets, blueprints, git repos, notification/alert
        //    config, SLA/maintenance/on-call, advisor state, and everything else tenant-keyed.
        Tenant? tenant = await db.Tenants.FindAsync([id], ct);
        if (tenant is not null)
        {
            db.Tenants.Remove(tenant);
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Counts the main things <see cref="DeleteTenantAsync"/> will remove, for a confirmation
    /// dialog. Read-only. Returns null if the tenant doesn't exist.
    /// </summary>
    public async Task<TenantPurgePreview?> GetTenantPurgePreviewAsync(Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Tenant? tenant = await db.Tenants.FindAsync([id], ct);
        if (tenant is null)
        {
            return null;
        }

        return new TenantPurgePreview(
            tenant.Name,
            Environments: await db.Environments.CountAsync(e => e.TenantId == id, ct),
            Customers: await db.Customers.CountAsync(c => c.TenantId == id, ct),
            Apps: await db.Apps.CountAsync(a => a.Customer.TenantId == id, ct),
            Deployments: await db.AppDeployments.CountAsync(d => d.App.Customer.TenantId == id, ct),
            Clusters: await db.KubernetesClusters.CountAsync(c => c.TenantId == id, ct),
            // Asked of Catalog. The count has to be exact — it is what the purge dialog shows
            // before a tenant is deleted — and the contract's tenant listing is exactly the rows
            // the old CountAsync counted.
            Components: (await catalog.GetComponentsForTenantAsync(id, ct)).Count,
            Secrets: await db.VaultSecrets.CountAsync(s => s.Vault.TenantId == id, ct),
            Dashboards: await db.Dashboards.CountAsync(x => x.TenantId == id, ct));
    }

    // --- Environment CRUD ---

    public async Task<List<Data.Environment>> GetEnvironmentsAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Environments
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.Name)
            .ToListAsync(ct);
    }

    public async Task<Data.Environment> CreateEnvironmentAsync(Guid tenantId, string name, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Data.Environment environment = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = name };
        db.Environments.Add(environment);
        await db.SaveChangesAsync(ct);
        return environment;
    }

    /// <summary>
    /// What unregistering this environment would do, for the confirmation to show before anything
    /// is touched. Read-only. Null when the tenant has no such environment — another tenant's
    /// included, which is answered exactly like one that does not exist.
    /// </summary>
    public async Task<EnvironmentUnregisterPlan?> GetEnvironmentUnregisterPlanAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool ours = await db.Environments.AnyAsync(e => e.Id == id && e.TenantId == tenantId, ct);

        if (!ours)
        {
            return null;
        }

        EnvironmentPlanReading reading = await PlanEnvironmentUnregisterAsync(db, tenantId, id, ct);
        return reading.Plan;
    }

    /// <summary>
    /// Unregisters an environment: EntKube forgets the deployment stage, and nothing on any cluster
    /// is touched.
    ///
    /// <para>An environment is the place every app's per-stage settings hang from, so a plain
    /// delete trips over all of them — eighteen tables hold it by a Restrict key — and two let go
    /// in a way that is worse than failing: an app secret or registry credential whose environment
    /// is set to nothing becomes one <i>shared by every environment of the app</i>. So the plan is
    /// read first, and the unregister carries out exactly that plan or nothing at all.</para>
    /// </summary>
    /// <param name="tenantId">Whose environment. Another tenant's is answered as not found.</param>
    /// <param name="seen">
    /// The plan the person was shown. If what would go with the environment is not what they saw,
    /// the unregister refuses with the fresh plan. Null means they were shown nothing, which only
    /// an environment that takes nothing along can be unregistered on.
    /// </param>
    /// <param name="removeCredentials">
    /// Whether the person asked for the secrets bound to the environment to be removed with it.
    /// </param>
    /// <param name="performedBy">Who is unregistering it, for the audit trail.</param>
    public async Task<EnvironmentUnregisterResult> UnregisterEnvironmentAsync(
        Guid tenantId, Guid id, EnvironmentUnregisterPlan? seen, bool removeCredentials = false,
        string? performedBy = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        EnvironmentUnregisterPlan plan = EnvironmentUnregisterPlan.Empty;

        try
        {
            // Everything happens in one serializable transaction, and the plan is read inside it,
            // so what we decide on is what we delete: a record that holds the environment by its
            // key and is added between our reading and our deleting makes the database abort one
            // of us rather than letting the delete take it along unseen. ⚠️ The three settings that
            // name the environment without a key (see below) are not covered on Postgres: one
            // written in that moment by another transaction survives, pointing at nothing.
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
                await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);

            // First, is this the tenant's environment at all — asked inside the transaction, so
            // two unregisters of one environment (a double click, two people) cannot both get
            // past it. Another tenant's environment is answered exactly like one that does not exist.
            string? environmentName = await db.Environments
                .Where(e => e.Id == id && e.TenantId == tenantId)
                .Select(e => e.Name)
                .FirstOrDefaultAsync(ct);

            if (environmentName is null)
            {
                return EnvironmentUnregisterResult.NotFound();
            }

            EnvironmentPlanReading reading = await PlanEnvironmentUnregisterAsync(db, tenantId, id, ct);
            plan = reading.Plan;

            // Anything that refuses the unregister outright is reported, and nothing is touched.
            if (plan.Blockers.Count > 0)
            {
                return EnvironmentUnregisterResult.Blocked(plan);
            }

            // What goes along must be what the person saw. A setting added since the dialog
            // opened was never shown, so we hand back the fresh plan instead of removing it.
            if (!plan.IsWhatWasShown(seen))
            {
                return EnvironmentUnregisterResult.PlanChanged(plan);
            }

            // Secrets bound to the environment go only with the person's explicit say-so. They
            // cannot stay behind either: unbinding one would share it with every environment.
            if (plan.Credentials.Count > 0 && !removeCredentials)
            {
                return EnvironmentUnregisterResult.CredentialsNotConfirmed(plan);
            }

            // The unregister goes into the trail first: who, which environment, and what went with
            // it. Written in this transaction, so a failed unregister leaves no record of success.
            db.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(),
                Action = "UnregisterEnvironment",
                ResourceKind = "Environment",
                ResourceName = environmentName,
                Details = DescribeEnvironmentUnregister(tenantId, id, plan),
                PerformedBy = performedBy,
                OccurredAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);

            // The just-in-time grants the plan judged to be history. A grant is the only record that
            // access was given, so before its row goes, the trail is told everything the row said:
            // who, to what, why, who approved it, and how it ended. Only those grants: one that
            // appeared since was never judged, so it is left to hold the environment, and the
            // delete below fails rather than forget access that may be live.
            foreach (JitGrant grant in reading.HistoricalGrants)
            {
                db.AuditEvents.Add(new AuditEvent
                {
                    Id = Guid.NewGuid(),
                    Action = "RemoveJitGrantRecord",
                    ResourceKind = "JitGrant",
                    ResourceName = grant.Id.ToString(),
                    Details = DescribeRemovedGrant(grant, environmentName, id),
                    PerformedBy = performedBy,
                    OccurredAt = DateTime.UtcNow,
                });
            }

            await db.SaveChangesAsync(ct);

            List<Guid> historicalGrantIds = [.. reading.HistoricalGrants.Select(g => g.Id)];
            await db.JitGrants.Where(g => historicalGrantIds.Contains(g.Id)).ExecuteDeleteAsync(ct);

            // The secrets bound to it. Each is deleted, never unbound. A git credential takes its
            // vaulted password or key along by cascade; a secret takes its version history.
            await db.VaultSecrets.Where(s => s.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.DockerRegistryCredentials.Where(c => c.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.CustomerGitCredentials.Where(c => c.EnvironmentId == id).ExecuteDeleteAsync(ct);

            // Each app's and customer's settings for this environment. They mean nothing once the
            // environment is gone, and every one of them would otherwise hold it by its key.
            await db.AppQuotas.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppRbacPolicies.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppNetworkPolicies.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppServicePorts.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.ConnectivityRules.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.ExternalDependencies.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.KedaScalers.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.KyvernoPolicies.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppAllowedCaches.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppAllowedDatabases.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppAllowedStorages.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.CustomerGitRepoPolicies.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);

            // Three settings name the environment with no key at all. Nothing would trip on them,
            // but they would point at an environment that no longer exists, and match nothing.
            await db.CertificateDistributions.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.OutboundMtlsCredentials.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.BlueprintVariableValues.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);

            // Then the links of apps and customers to it, and the environment itself.
            await db.CustomerEnvironments.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            await db.AppEnvironments.Where(x => x.EnvironmentId == id).ExecuteDeleteAsync(ct);
            int removed = await db.Environments.Where(e => e.Id == id && e.TenantId == tenantId).ExecuteDeleteAsync(ct);

            // Somebody else's unregister got there first. Leaving the transaction uncommitted
            // rolls ours back, so the trail records one unregister, not two.
            if (removed == 0)
            {
                return EnvironmentUnregisterResult.NotFound();
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
        {
            // A reference nobody mapped yet, or a concurrent change the serializable transaction
            // would not let through. The transaction rolls back, nothing is half-deleted, and the
            // person is told what happened instead of seeing the page crash.
            return EnvironmentUnregisterResult.FromDatabaseRefusal(plan, ex);
        }

        return EnvironmentUnregisterResult.Unregistered(plan);
    }

    /// <summary>The audit trail's account of an environment's unregister.</summary>
    private static string DescribeEnvironmentUnregister(Guid tenantId, Guid environmentId, EnvironmentUnregisterPlan plan)
    {
        // This tenant's settings and secrets by name, another tenant's records as a count — the
        // same rule as the dialog.
        string settings = plan.Settings.Count == 0 ? "none" : string.Join("; ", plan.Settings);
        string secrets = plan.Credentials.Count == 0
            ? "none"
            : string.Join("; ", plan.Credentials.Select(c => $"{c.Name} of {c.Owner} ({c.Kind}, {c.Id})"));
        string others = plan.OtherTenantsRecords == 0 ? "" : $" Records of another tenant removed: {plan.OtherTenantsRecords}.";

        return EnvironmentUnregisterWording.FitAuditDetails(
            $"Environment {environmentId} of tenant {tenantId} unregistered; nothing on any cluster was touched. " +
            $"Settings removed: {settings}. Secrets removed: {secrets}.{others}");
    }

    /// <summary>
    /// What the plan reading found: the plan the person sees, and the just-in-time grants it judged
    /// to be history — the only ones the unregister may delete.
    /// </summary>
    private sealed record EnvironmentPlanReading(EnvironmentUnregisterPlan Plan, IReadOnlyList<JitGrant> HistoricalGrants);

    /// <summary>
    /// Everything a just-in-time grant's row said, for the trail that outlives it: the grant is the
    /// only record that the access was given.
    /// </summary>
    private static string DescribeRemovedGrant(JitGrant grant, string environmentName, Guid environmentId)
    {
        static string When(DateTime? at) => at is null ? "never" : at.Value.ToString("o", System.Globalization.CultureInfo.InvariantCulture);

        return EnvironmentUnregisterWording.FitAuditDetails(
            $"Just-in-time access record removed with environment {environmentName} ({environmentId}). " +
            $"Grant {grant.Id} of tenant {grant.TenantId}: {grant.RequestedBy} (user {grant.UserId}) to app {grant.App.Name} ({grant.AppId}), " +
            $"namespace {grant.Namespace} on cluster {grant.KubernetesClusterId}, level {grant.Level} (asked {grant.RequestedLevel}). " +
            $"Reason: {grant.Reason}. Ticket: {grant.TicketRef ?? "none"}. Requested {When(grant.RequestedAt)}. " +
            $"Approved {When(grant.ApprovedAt)} by {grant.ApprovedBy ?? "nobody"}. Denied {When(grant.DeniedAt)} by {grant.DeniedBy ?? "nobody"}. " +
            $"Expires {When(grant.ExpiresAt)}. Revoked {When(grant.RevokedAt)} by {grant.RevokedBy ?? "nobody"} ({grant.RevokeReason ?? "no reason"}). " +
            $"Torn down {When(grant.TornDownAt)}. Last used {When(grant.LastUsedAt)}.");
    }

    /// <summary>A record that names the environment: whose it is, and what the person knows it as.</summary>
    private sealed record EnvironmentRow(Guid TenantId, string Name);

    /// <summary>A secret of the environment that something outside it uses: whose that is, and what.</summary>
    private sealed record EnvironmentSecretUse(Guid TenantId, string Secret, string Kind, string User);

    /// <summary>
    /// Reads what unregistering the environment would do. Every query asks by the environment
    /// alone, not by tenant, because the delete does the same: a record of another tenant that
    /// names this environment would go too, so it is counted here, and never named.
    /// </summary>
    private static async Task<EnvironmentPlanReading> PlanEnvironmentUnregisterAsync(
        ApplicationDbContext db, Guid tenantId, Guid id, CancellationToken ct)
    {
        List<string> blockers = [];
        List<string> settings = [];
        int otherTenantsRecords = 0;

        // ── What refuses it ──────────────────────────────────────────────────

        // The clusters registered in it. Each cluster's own unregister is where its deployments,
        // links and settings are shown and decided on, so the person is sent there first.
        List<EnvironmentRow> clusters = await db.KubernetesClusters
            .Where(c => c.EnvironmentId == id)
            .Select(c => new EnvironmentRow(c.TenantId, c.Name))
            .ToListAsync(ct);

        if (clusters.Count > 0)
        {
            blockers.Add(
                $"Clusters registered in it: {NamesAndOthers(clusters, tenantId)}. " +
                "Unregister each first; its own confirmation shows what goes with it.");
        }

        // A deployment of this environment on a cluster registered elsewhere. No cluster's
        // unregister would take it, so it is named here.
        List<AppDeployment> strayDeployments = await db.AppDeployments.AsNoTracking()
            .Include(d => d.App).ThenInclude(a => a.Customer)
            .Include(d => d.Cluster)
            .Where(d => d.EnvironmentId == id && d.Cluster.EnvironmentId != id)
            .ToListAsync(ct);

        foreach (AppDeployment deployment in strayDeployments.Where(d => d.App.Customer.TenantId == tenantId).OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            blockers.Add(
                $"Deployment {deployment.App.Name}/{deployment.Name} on cluster {deployment.Cluster.Name} belongs to this environment. " +
                "Remove it from the app first.");
        }

        int othersDeployments = strayDeployments.Count(d => d.App.Customer.TenantId != tenantId);

        if (othersDeployments > 0)
        {
            blockers.Add($"{othersDeployments} deployment(s) of another tenant belong to this environment.");
        }

        // Storage. A storage link names a bucket and carries its credentials, and data services
        // anywhere may back up to it; deleting the environment would cascade it away and leave
        // those backups with no target. It is removed deliberately, on its own page.
        List<EnvironmentRow> storage = await db.StorageLinks
            .Where(l => l.EnvironmentId == id)
            .Select(l => new EnvironmentRow(l.TenantId, l.Name))
            .ToListAsync(ct);

        if (storage.Count > 0)
        {
            blockers.Add(
                $"Storage that belongs to this environment: {NamesAndOthers(storage, tenantId)}. " +
                "Remove it on the Storage page first; data services may back up to it.");
        }

        // Just-in-time access. A grant waiting for a decision, or approved and not torn down, may
        // have a Role and RoleBinding live on a cluster — or be about to. Status is derived from
        // timestamps, so each grant is asked rather than the database. Every other grant is history.
        DateTime now = DateTime.UtcNow;
        List<JitGrant> grants = await db.JitGrants.AsNoTracking()
            .Include(g => g.App)
            .Where(g => g.EnvironmentId == id)
            .ToListAsync(ct);
        List<JitGrant> historicalGrants = [];
        int ourHistory = 0;

        foreach (JitGrant grant in grants)
        {
            JitGrantStatus status = grant.StatusAt(now);
            bool ended = grant.RevokedAt is not null || grant.DeniedAt is not null || grant.TornDownAt is not null;
            bool mayHaveAccess = !ended && (status == JitGrantStatus.Pending || grant.ApprovedAt is not null);

            if (!mayHaveAccess)
            {
                historicalGrants.Add(grant);

                if (grant.TenantId == tenantId)
                {
                    ourHistory++;
                }
                else
                {
                    otherTenantsRecords++;
                }

                continue;
            }

            if (grant.TenantId != tenantId)
            {
                blockers.Add("Just-in-time access of another tenant may be live in this environment.");
                continue;
            }

            // A request nobody has decided on has no access to revoke yet: an approver denies it,
            // or the requester withdraws it. An active one is revoked, which takes its access off
            // the cluster while EntKube can still reach it. One that ran out is no longer anybody's
            // to revoke: EntKube removes its access from the cluster on its own, and retries.
            string instruction = status switch
            {
                JitGrantStatus.Pending => "Deny or withdraw the request first.",
                JitGrantStatus.Active => "Revoke it first, so its access is removed from the cluster while EntKube can still reach it.",
                _ => "EntKube has not yet removed its access from the cluster, and retries that on its own; try again once it has.",
            };

            blockers.Add(
                $"Just-in-time access for {grant.RequestedBy} to {grant.App.Name} ({grant.Namespace}) is {status.ToString().ToLowerInvariant()}. " +
                instruction);
        }

        // A git repository that signs in with a git credential of this environment. Removing the
        // credential would set the repository's link to nothing, and its next clone would fail.
        List<GitRepository> repositoriesSigningIn = await db.GitRepositories.AsNoTracking()
            .Include(r => r.CustomerGitCredential)
            .Where(r => r.CustomerGitCredential != null && r.CustomerGitCredential.EnvironmentId == id)
            .ToListAsync(ct);

        foreach (GitRepository repository in repositoriesSigningIn.OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            blockers.Add(repository.TenantId == tenantId
                ? $"Git repository {repository.Name} signs in with the git credential {repository.CustomerGitCredential!.Name}, " +
                  "which belongs to this environment. Give the repository another credential first."
                : "A git repository of another tenant signs in with a git credential of this environment.");
        }

        // A secret bound to this environment that something outside it uses: a certificate
        // distribution or an outbound mTLS credential for another environment, or for every one.
        // Removing the secret would leave that pointing at nothing.
        List<EnvironmentSecretUse> secretUses = await (
                from d in db.CertificateDistributions
                join s in db.VaultSecrets on d.VaultSecretId equals s.Id
                where s.EnvironmentId == id && (d.EnvironmentId == null || d.EnvironmentId != id)
                select new EnvironmentSecretUse(d.TenantId, s.Name, "certificate distribution", d.Name))
            .ToListAsync(ct);
        secretUses.AddRange(await (
                from m in db.OutboundMtlsCredentials
                join s in db.VaultSecrets on m.VaultSecretId equals s.Id
                where s.EnvironmentId == id && (m.EnvironmentId == null || m.EnvironmentId != id)
                select new EnvironmentSecretUse(m.TenantId, s.Name, "outbound mTLS credential", m.Name))
            .ToListAsync(ct));

        // A mail server that signs people in through an app's OAuth client registration, picked by
        // the secret's id. Removing the secret would leave the server on issuer and audience values
        // nobody could derive again.
        secretUses.AddRange(await (
                from c in db.StalwartComponentConfigs
                join s in db.VaultSecrets on c.OidcAppRegistrationSecretId equals (Guid?)s.Id
                where s.EnvironmentId == id
                select new EnvironmentSecretUse(c.TenantId, s.Name, "mail server", c.Hostname))
            .ToListAsync(ct));

        foreach (EnvironmentSecretUse use in secretUses.OrderBy(u => u.Secret, StringComparer.Ordinal).ThenBy(u => u.User, StringComparer.Ordinal))
        {
            blockers.Add(use.TenantId == tenantId
                ? $"The secret {use.Secret} is used by the {use.Kind} {use.User}, outside this environment. Point it at another secret first."
                : $"A secret of this environment is used by a {use.Kind} of another tenant.");
        }

        // ── What goes with it ────────────────────────────────────────────────

        // Each kind is one line of this tenant's records by name; another tenant's are counted.
        void Add(string kind, IEnumerable<EnvironmentRow> rows)
        {
            List<EnvironmentRow> all = [.. rows];
            List<string> ours = [.. all.Where(r => r.TenantId == tenantId).Select(r => r.Name)];
            otherTenantsRecords += all.Count - ours.Count;

            if (ours.Count > 0)
            {
                settings.Add($"{kind}: {Grouped(ours)}");
            }
        }

        Add("App links", await db.AppEnvironments
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));

        Add("Customer memberships", await db.CustomerEnvironments
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.Customer.TenantId, x.Customer.Name))
            .ToListAsync(ct));

        Add("Resource quotas", await db.AppQuotas
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));

        Add("RBAC policies", await db.AppRbacPolicies
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name + "/" + x.ServiceAccountName))
            .ToListAsync(ct));

        Add("Network policies", await db.AppNetworkPolicies
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name + "/" + x.Name))
            .ToListAsync(ct));

        // Ports and dependencies carry a number, which is put into words here rather than asked of
        // the database.
        List<AppServicePort> ports = await db.AppServicePorts.AsNoTracking()
            .Include(x => x.App).ThenInclude(a => a.Customer)
            .Where(x => x.EnvironmentId == id)
            .ToListAsync(ct);
        Add("Service ports", ports.Select(x => new EnvironmentRow(x.App.Customer.TenantId, $"{x.App.Name}/{x.ServiceName}:{x.Port}")));

        Add("Connectivity rules", await db.ConnectivityRules
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));

        List<ExternalDependency> dependencies = await db.ExternalDependencies.AsNoTracking()
            .Include(x => x.App).ThenInclude(a => a.Customer)
            .Where(x => x.EnvironmentId == id)
            .ToListAsync(ct);
        Add("External dependencies", dependencies.Select(x => new EnvironmentRow(x.App.Customer.TenantId, $"{x.App.Name} → {x.Host}:{x.Port}")));

        Add("KEDA scalers", await db.KedaScalers
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.TenantId, x.App.Name + "/" + x.Name))
            .ToListAsync(ct));

        // A Kyverno policy may have no name of its own; its kind names it then.
        List<KyvernoPolicy> kyverno = await db.KyvernoPolicies.AsNoTracking()
            .Where(x => x.EnvironmentId == id)
            .ToListAsync(ct);
        Add("Kyverno policies", kyverno.Select(x => new EnvironmentRow(x.TenantId, x.Name ?? x.PolicyType.ToString())));

        // Which databases, caches and storage an app may use in this environment: one line for all three.
        List<EnvironmentRow> allowances = [];
        allowances.AddRange(await db.AppAllowedDatabases
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));
        allowances.AddRange(await db.AppAllowedCaches
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));
        allowances.AddRange(await db.AppAllowedStorages
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.App.Customer.TenantId, x.App.Name))
            .ToListAsync(ct));
        Add("Service allowances", allowances);

        Add("Git repository policies", await db.CustomerGitRepoPolicies
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.Customer.TenantId, x.Customer.Name + ": " + x.UrlPattern))
            .ToListAsync(ct));

        Add("Certificate distributions", await db.CertificateDistributions
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.TenantId, x.Name))
            .ToListAsync(ct));

        // An outbound mTLS credential holds its app by id alone, so the app's name is looked up.
        Add("Outbound mTLS", await (
                from m in db.OutboundMtlsCredentials
                join a in db.Apps on m.AppId equals a.Id into apps
                from a in apps.DefaultIfEmpty()
                where m.EnvironmentId == id
                select new EnvironmentRow(m.TenantId, (a != null ? a.Name : "an app") + "/" + m.Name))
            .ToListAsync(ct));

        Add("Blueprint variable values", await db.BlueprintVariableValues
            .Where(x => x.EnvironmentId == id)
            .Select(x => new EnvironmentRow(x.Variable.Blueprint.TenantId, x.Variable.Name))
            .ToListAsync(ct));

        if (ourHistory > 0)
        {
            settings.Add($"Just-in-time access history: {ourHistory} {(ourHistory == 1 ? "grant" : "grants")}");
        }

        // ── Secrets bound to it ──────────────────────────────────────────────

        // Named by what they are and whose; the app's name is looked up by id, as a secret may
        // belong to no app at all.
        List<EnvironmentCredential> credentials = [];
        int otherTenantsSecrets = 0;

        List<VaultSecret> secrets = await db.VaultSecrets.AsNoTracking()
            .Include(s => s.Vault)
            .Include(s => s.App)
            .Where(s => s.EnvironmentId == id)
            .ToListAsync(ct);
        List<DockerRegistryCredential> registryCredentials = await db.DockerRegistryCredentials.AsNoTracking()
            .Include(c => c.Vault)
            .Include(c => c.App)
            .Where(c => c.EnvironmentId == id)
            .ToListAsync(ct);
        List<CustomerGitCredential> gitCredentials = await db.CustomerGitCredentials.AsNoTracking()
            .Include(c => c.Customer)
            .Where(c => c.EnvironmentId == id)
            .ToListAsync(ct);

        foreach (VaultSecret secret in secrets)
        {
            if (secret.Vault.TenantId == tenantId)
            {
                credentials.Add(new EnvironmentCredential(secret.Id, EnvironmentCredentialKind.VaultSecret, secret.Name, secret.App?.Name ?? "the tenant"));
            }
            else
            {
                otherTenantsSecrets++;
            }
        }

        foreach (DockerRegistryCredential credential in registryCredentials)
        {
            if (credential.Vault.TenantId == tenantId)
            {
                credentials.Add(new EnvironmentCredential(credential.Id, EnvironmentCredentialKind.RegistryCredential, credential.Name, credential.App?.Name ?? "the tenant"));
            }
            else
            {
                otherTenantsSecrets++;
            }
        }

        foreach (CustomerGitCredential credential in gitCredentials)
        {
            if (credential.TenantId == tenantId)
            {
                credentials.Add(new EnvironmentCredential(credential.Id, EnvironmentCredentialKind.GitCredential, credential.Name, credential.Customer.Name));
            }
            else
            {
                otherTenantsSecrets++;
            }
        }

        // Another tenant's secret bound to this environment. Secrets go only when somebody who may
        // remove them asks, and nobody in this tenant may decide for another one, so it refuses —
        // counted, never named.
        if (otherTenantsSecrets > 0)
        {
            blockers.Add(
                $"{(otherTenantsSecrets == 1 ? "1 secret" : $"{otherTenantsSecrets} secrets")} of another tenant " +
                $"{(otherTenantsSecrets == 1 ? "is" : "are")} bound to this environment. They are not this tenant's to remove; " +
                "ask an EntKube administrator to look into it.");
        }

        EnvironmentUnregisterPlan plan = new(
            blockers,
            settings,
            [.. credentials.OrderBy(c => c.Kind).ThenBy(c => c.Owner, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal)])
        {
            OtherTenantsRecords = otherTenantsRecords,
        };

        return new EnvironmentPlanReading(plan, historicalGrants);
    }

    /// <summary>This tenant's names, in order, and how many more belong to another tenant.</summary>
    private static string NamesAndOthers(IEnumerable<EnvironmentRow> rows, Guid tenantId)
    {
        List<EnvironmentRow> all = [.. rows];
        string ours = string.Join(", ", all.Where(r => r.TenantId == tenantId).Select(r => r.Name).Order(StringComparer.Ordinal));
        int others = all.Count(r => r.TenantId != tenantId);

        if (others == 0)
        {
            return ours;
        }

        return ours.Length == 0 ? $"{others} of another tenant" : $"{ours} and {others} of another tenant";
    }

    /// <summary>Names in order, a name that occurs more than once said once with its count.</summary>
    private static string Grouped(IEnumerable<string> names) =>
        string.Join(", ", names
            .GroupBy(n => n, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Count() == 1 ? g.Key : $"{g.Key} (×{g.Count()})"));

    // --- Customer CRUD ---

    public async Task<List<Customer>> GetCustomersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Customers
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    /// <param name="tenantId">
    /// Whose customer. No caller today — it is public surface, so it is scoped like the rest
    /// rather than left as the one unscoped way in.
    /// </param>
    public async Task<Customer?> GetCustomerAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // FindAsync takes a key and cannot carry a predicate.
        return await db.Customers
            .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, ct);
    }

    /// <summary>
    /// Creates a customer. When <paramref name="environmentId"/> is given the customer
    /// becomes a member of that environment only — it is not added to every environment
    /// in the tenant. Pass null when creating from a tenant-wide list, and add the
    /// customer to environments afterwards with <see cref="AddCustomerToEnvironmentAsync"/>.
    /// </summary>
    public async Task<Customer> CreateCustomerAsync(Guid tenantId, string name, Guid? environmentId = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = name };
        db.Customers.Add(customer);

        if (environmentId is { } envId)
        {
            db.CustomerEnvironments.Add(new CustomerEnvironment { CustomerId = customer.Id, EnvironmentId = envId });
        }

        await db.SaveChangesAsync(ct);
        return customer;
    }

    // --- Customer ↔ environment membership ---

    /// <summary>
    /// All customer/environment memberships in a tenant, as (CustomerId, EnvironmentId) pairs.
    /// </summary>
    public async Task<List<CustomerEnvironment>> GetCustomerEnvironmentsAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.CustomerEnvironments
            .Where(ce => ce.Customer.TenantId == tenantId)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Adds a customer to an environment. Idempotent — an existing membership is left alone.
    /// </summary>
    /// <param name="tenantId">Whose customer and whose environment — both, because this is a pairing.</param>
    public async Task<bool> AddCustomerToEnvironmentAsync(
        Guid tenantId, Guid customerId, Guid environmentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool customerIsTenants = await db.Customers
            .AnyAsync(c => c.Id == customerId && c.TenantId == tenantId, ct);
        bool environmentIsTenants = await db.Environments
            .AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);

        if (!customerIsTenants || !environmentIsTenants)
        {
            throw new InvalidOperationException(
                "The customer or the environment does not belong to this tenant.");
        }

        bool exists = await db.CustomerEnvironments
            .AnyAsync(ce => ce.CustomerId == customerId && ce.EnvironmentId == environmentId, ct);

        if (exists)
        {
            return false;
        }

        db.CustomerEnvironments.Add(new CustomerEnvironment { CustomerId = customerId, EnvironmentId = environmentId });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Removes a customer from an environment. Refuses while the customer still has apps
    /// deployed there — dropping the membership would hide those apps from the tree.
    /// </summary>
    public async Task<bool> RemoveCustomerFromEnvironmentAsync(
        Guid tenantId, Guid customerId, Guid environmentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool pairIsTenants = await db.Customers
            .AnyAsync(c => c.Id == customerId && c.TenantId == tenantId, ct)
            && await db.Environments
                .AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);

        if (!pairIsTenants)
        {
            return false;
        }

        bool hasApps = await db.AppEnvironments
            .AnyAsync(ae => ae.EnvironmentId == environmentId && ae.App.CustomerId == customerId, ct);

        if (hasApps)
        {
            return false;
        }

        await db.CustomerEnvironments
            .Where(ce => ce.CustomerId == customerId && ce.EnvironmentId == environmentId)
            .ExecuteDeleteAsync(ct);

        return true;
    }

    /// <param name="tenantId">
    /// Whose customer. ⚠️ A customer is the root of an app tree — apps, their deployments,
    /// their routes and bindings all hang off it — so removing one is the largest single
    /// deletion a tenant page can ask for.
    /// </param>
    public async Task<bool> DeleteCustomerAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Customer? customer = await db.Customers
            .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, ct);

        if (customer is null)
        {
            return false;
        }

        // The customer's applications go with it; their knowledge first (phase 11: Restrict).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await DeleteAppKnowledgeAsync(db, tenantId, db.Apps.Where(a => a.CustomerId == id).Select(a => a.Id), ct);
        db.Customers.Remove(customer);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// An application's knowledge, removed before the application is (helpdesk phase 11). Its
    /// answers hold the app by a Restrict key on purpose — so this step cannot be forgotten silently,
    /// which would leave a deleted (perhaps patient-data) application's access notes in the
    /// tenant-wide knowledge base. Today's meaning is kept: the runbook goes with its application.
    /// Links first (one side does not cascade); revisions and given-on-ticket rows cascade.
    /// </summary>
    private static async Task DeleteAppKnowledgeAsync(ApplicationDbContext db, Guid tenantId, IQueryable<Guid> appIds, CancellationToken ct)
    {
        IQueryable<Guid> answers = db.KbAnswers
            .Where(a => a.TenantId == tenantId && a.AppId != null && appIds.Contains(a.AppId.Value))
            .Select(a => a.Id);

        await db.KbAnswerLinks.Where(l => answers.Contains(l.AnswerId) || answers.Contains(l.RelatedId)).ExecuteDeleteAsync(ct);
        await db.KbAnswers.Where(a => a.TenantId == tenantId && a.AppId != null && appIds.Contains(a.AppId.Value)).ExecuteDeleteAsync(ct);
        await db.KnowledgeSectionMoves.Where(m => m.TenantId == tenantId && appIds.Contains(m.AppId)).ExecuteDeleteAsync(ct);
    }

    // --- App CRUD ---

    /// <param name="tenantId">
    /// Whose customer. <c>App</c> carries no tenant of its own — it reaches one through its
    /// customer — so the predicate is the traversal the rest of this file uses.
    /// </param>
    public async Task<List<App>> GetAppsAsync(
        Guid tenantId, Guid customerId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Apps
            .Where(a => a.CustomerId == customerId && a.Customer.TenantId == tenantId)
            .Include(a => a.AppEnvironments)
                .ThenInclude(ae => ae.Environment)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Every app in a tenant, grouped by customer, in one query.
    ///
    /// The tree used to fetch these a customer at a time, which is a round trip and a
    /// DbContext per customer before the page could draw anything. One query is not
    /// faster because the database minds the work — it is faster because the page stops
    /// paying the latency of a hundred sequential trips to get it.
    /// </summary>
    public async Task<Dictionary<Guid, List<App>>> GetAppsByCustomerAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        List<App> apps = await db.Apps
            .Where(a => a.Customer.TenantId == tenantId)
            .Include(a => a.AppEnvironments)
                .ThenInclude(ae => ae.Environment)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);

        return apps
            .GroupBy(a => a.CustomerId)
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <param name="tenantId">
    /// Whose customer. The customer is the only thing tying a new app to a tenant, so it is
    /// checked before the row is written — otherwise an app lands under whichever customer the
    /// caller named.
    /// </param>
    public async Task<App> CreateAppAsync(
        Guid tenantId, Guid customerId, string name, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool customerIsTenants = await db.Customers
            .AnyAsync(c => c.Id == customerId && c.TenantId == tenantId, ct);

        if (!customerIsTenants)
        {
            throw new InvalidOperationException(
                "Customer not found, or it does not belong to this tenant.");
        }

        App app = new() { Id = Guid.NewGuid(), CustomerId = customerId, Name = name };
        db.Apps.Add(app);
        await db.SaveChangesAsync(ct);
        return app;
    }

    public async Task<bool> RenameAppAsync(
        Guid tenantId, Guid id, string newName, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // FindAsync cannot carry a predicate, which is how this stayed tenant-less: it takes a
        // key and nothing else. A query can say whose app it is.
        App? app = await db.Apps
            .FirstOrDefaultAsync(a => a.Id == id && a.Customer.TenantId == tenantId, ct);
        if (app is null) return false;

        app.Name = newName.Trim();
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <param name="tenantId">
    /// Whose app. An input, and this is the one to read twice: the method deletes the app and
    /// cascades, and the <c>ExecuteDeleteAsync</c> below removes <c>ConnectivityRules</c> that
    /// <em>other</em> apps own, matched only on <c>PeerAppId</c>. Keyed by an id alone it would
    /// delete another tenant's application and silently take their connectivity rules with it.
    /// </param>
    public async Task<bool> DeleteAppAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        App? app = await db.Apps
            .FirstOrDefaultAsync(a => a.Id == id && a.Customer.TenantId == tenantId, ct);

        if (app is null)
        {
            return false;
        }

        // Connectivity rules where OTHER apps reference this app as a peer are held by a
        // Restrict FK (ConnectivityRule.PeerApp), so they must be cleared first or the
        // delete fails. Rules this app owns cascade with it.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ConnectivityRules.Where(r => r.PeerAppId == id).ExecuteDeleteAsync(ct);
        await DeleteAppKnowledgeAsync(db, tenantId, db.Apps.Where(a => a.Id == id).Select(a => a.Id), ct);

        db.Apps.Remove(app);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <param name="tenantId">
    /// Whose app and whose environment — <b>both</b> are checked. A link is a pairing, so an
    /// unscoped version does not merely read the wrong row: it can attach one tenant's app to
    /// another tenant's environment, and the branch below then adds a <c>CustomerEnvironment</c>,
    /// writing that customer into the other tenant's tree.
    /// </param>
    public async Task LinkAppToEnvironmentAsync(
        Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool appIsTenants = await db.Apps
            .AnyAsync(a => a.Id == appId && a.Customer.TenantId == tenantId, ct);
        bool environmentIsTenants = await db.Environments
            .AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);

        if (!appIsTenants || !environmentIsTenants)
        {
            throw new InvalidOperationException(
                "The app or the environment does not belong to this tenant.");
        }

        bool exists = await db.AppEnvironments
            .AnyAsync(ae => ae.AppId == appId && ae.EnvironmentId == environmentId, ct);

        if (!exists)
        {
            db.AppEnvironments.Add(new AppEnvironment { AppId = appId, EnvironmentId = environmentId });

            // Deploying an app into an environment implies its customer belongs there —
            // otherwise the app would have nowhere to hang in the tenant tree.
            Guid customerId = await db.Apps.Where(a => a.Id == appId).Select(a => a.CustomerId).FirstAsync(ct);

            bool member = await db.CustomerEnvironments
                .AnyAsync(ce => ce.CustomerId == customerId && ce.EnvironmentId == environmentId, ct);

            if (!member)
            {
                db.CustomerEnvironments.Add(new CustomerEnvironment { CustomerId = customerId, EnvironmentId = environmentId });
            }

            await db.SaveChangesAsync(ct);
        }
    }

    public async Task UnlinkAppFromEnvironmentAsync(
        Guid tenantId, Guid appId, Guid environmentId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        AppEnvironment? link = await db.AppEnvironments
            .FirstOrDefaultAsync(
                ae => ae.AppId == appId && ae.EnvironmentId == environmentId
                   && ae.App.Customer.TenantId == tenantId, ct);

        if (link is not null)
        {
            db.AppEnvironments.Remove(link);
            await db.SaveChangesAsync(ct);
        }
    }

    // --- Group CRUD ---

    public async Task<List<Group>> GetGroupsAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Groups
            .Where(g => g.TenantId == tenantId)
            .Include(g => g.Memberships)
            .OrderBy(g => g.Name)
            .ToListAsync(ct);
    }

    public async Task<Group> CreateGroupAsync(Guid tenantId, string name, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Group group = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = name };
        db.Groups.Add(group);
        await db.SaveChangesAsync(ct);
        return group;
    }

    /// <param name="tenantId">Whose group.</param>
    public async Task<bool> DeleteGroupAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        Group? group = await db.Groups
            .FirstOrDefaultAsync(g => g.Id == id && g.TenantId == tenantId, ct);

        if (group is null)
        {
            return false;
        }

        db.Groups.Remove(group);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Returns all apps across all customers of a tenant, each with its Customer included.</summary>
    public async Task<List<App>> GetAppsWithCustomersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Apps
            .Include(a => a.Customer)
            .Where(a => a.Customer.TenantId == tenantId)
            .OrderBy(a => a.Customer.Name).ThenBy(a => a.Name)
            .ToListAsync(ct);
    }

    // --- Kubernetes Cluster CRUD ---

    public async Task<List<KubernetesCluster>> GetClustersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.KubernetesClusters
            .Where(c => c.TenantId == tenantId)
            .Include(c => c.Environment)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    public async Task<KubernetesCluster> CreateClusterAsync(
        Guid tenantId, Guid environmentId, string name, string apiServerUrl,
        string? contextName = null, string? kubeconfig = null,
        DateTime? kubeconfigExpiresAt = null, string? updatedBy = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        KubernetesCluster cluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Name = name,
            ApiServerUrl = apiServerUrl,
            ContextName = contextName,
        };

        db.KubernetesClusters.Add(cluster);
        await db.SaveChangesAsync(ct);

        // The kubeconfig is sensitive and is stored encrypted in the tenant vault (not as a
        // plaintext column). SetClusterKubeconfigAsync writes the secret and back-references it
        // on the cluster via KubeconfigSecretId; the interceptor resolves it on future loads.
        if (!string.IsNullOrWhiteSpace(kubeconfig))
        {
            KubeconfigBundle bundle = new()
            {
                ConfigYaml = kubeconfig,
                ContextName = contextName,
                ApiServerUrl = apiServerUrl,
                ExpiresAt = kubeconfigExpiresAt,
            };

            (bool ok, string? error, Guid? secretId) =
                await vault.SetClusterKubeconfigAsync(tenantId, cluster.Id, bundle, updatedBy, ct);
            if (!ok)
            {
                throw new InvalidOperationException(error ?? "Failed to store the cluster kubeconfig.");
            }

            // Reflect the just-persisted id on the returned entity. The plaintext is deliberately
            // NOT set back: all three callers read only Name and Id, so assigning it handed a
            // cluster credential to callers that never asked for one — and anything that does need
            // it later gets it from the vault through the materialization interceptor.
            cluster.KubeconfigSecretId = secretId;
        }

        return cluster;
    }

    /// <param name="tenantId">
    /// Whose cluster. ⚠️ This is the registration EntKube reaches the cluster through —
    /// removing the row does not touch the cluster itself, which is worse than it sounds: the
    /// cluster keeps running and serving traffic with nothing left that can manage it.
    /// </param>
    public async Task<bool> DeleteClusterAsync(
        Guid tenantId, Guid id, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        KubernetesCluster? cluster = await db.KubernetesClusters
            .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return false;
        }

        db.KubernetesClusters.Remove(cluster);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // --- User lookup ---

    /// <summary>
    /// Finds an application user by their email address. Used when granting
    /// portal access — the admin types an email and we look up the user.
    /// </summary>
    public async Task<ApplicationUser?> FindUserByEmailAsync(
        string email, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        return await db.Users
            .FirstOrDefaultAsync(u => u.Email == email, ct);
    }
}

/// <summary>Headline counts of what removing a tenant from the app will delete.</summary>
public record TenantPurgePreview(
    string TenantName,
    int Environments,
    int Customers,
    int Apps,
    int Deployments,
    int Clusters,
    int Components,
    int Secrets,
    int Dashboards)
{
    public int Total => Environments + Customers + Apps + Deployments
        + Clusters + Components + Secrets + Dashboards;
}
