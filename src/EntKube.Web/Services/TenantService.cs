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

        // The tenant's cluster components, asked of Catalog — the module that owns them — before
        // the transaction opens. A few rows of other modules point at them, and must let go of
        // them before the clusters go (step 2).
        List<Guid> tenantComponentIds = (await catalog.GetComponentsForTenantAsync(id, ct)).Select(c => c.Id).ToList();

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
        // Support records that NAME an app without belonging to it: tickets, time entries and a
        // ticket bridge's default app. They go later, with their customer, so until
        // then they still point at the apps — and the database refused to delete an app a ticket
        // named ("FK_Tickets_Apps_AppId", reported from a running installation). The link is
        // optional on every one of them, so we clear it. This tenant's own records still go with
        // their customer a moment later; a record of ANOTHER tenant that names one of these apps is
        // kept, without the link to an app that no longer exists.
        await db.Tickets.Where(t => t.App!.Customer.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.AppId, (Guid?)null), ct);
        await db.TimeEntries.Where(e => e.App!.Customer.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.AppId, (Guid?)null), ct);

        // A work authorisation is different: its links are what it approved. One with neither a
        // ticket nor an app is the customer's go-ahead for the whole month — and with no hours,
        // without a ceiling — so clearing the link would turn "yes, for this ticket" into "yes, for
        // everything". An authorisation given for a ticket or an app that is going therefore goes
        // with it, whichever tenant holds it (another tenant can, for a ticket that was moved here).
        // The time logged against it stays: a time entry lets go of its authorisation by itself.
        await db.WorkAuthorisations.Where(w => w.App!.Customer.TenantId == id || w.Ticket!.TenantId == id)
            .ExecuteDeleteAsync(ct);
        // A contract contact is the same: one without an app is the contact for the customer's
        // whole portfolio, so clearing the link would make another tenant's contact for one of
        // our apps their contact for everything. It goes with the app it was named for.
        await db.ContractContacts.Where(c => c.App!.Customer.TenantId == id)
            .ExecuteDeleteAsync(ct);
        await db.TicketBridgeConnections.Where(c => c.DefaultApp!.Customer.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DefaultAppId, (Guid?)null), ct);

        // An application contract can name another app as its parent. Both apps go in the same
        // statement below, and whether the database deletes the parent or the contract first is
        // its own choice — so the parent link is cleared before it gets to choose.
        await db.ApplicationContracts.Where(c => c.ParentApp!.Customer.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ParentAppId, (Guid?)null), ct);

        // Just-in-time grants hold their app, customer, environment and cluster all by Restrict,
        // and nothing deleted them, so a single grant ever issued blocked the purge. They go now.
        // As with all infrastructure in a purge, any access a grant still has on a cluster is left
        // there; EntKube only forgets the record.
        await db.JitGrants.Where(g => g.TenantId == id).ExecuteDeleteAsync(ct);

        // A deployment's resource tree points child resources at their parent by Restrict. The
        // whole tree goes with its deployment, but a database that checks row by row would trip
        // on a parent deleted before its child, so the tree is flattened first.
        await db.DeploymentResources.Where(r => r.Deployment.App.Customer.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.ParentResourceId, (Guid?)null), ct);

        // Apps → cascades deployments and every app-scoped child that Restrict-refs Env/Cluster.
        await db.Apps.Where(a => a.Customer.TenantId == id).ExecuteDeleteAsync(ct);
        // VPN tunnels → cascades local endpoints that Restrict-ref Cluster.
        await db.VpnTunnels.Where(v => v.TenantId == id).ExecuteDeleteAsync(ct);
        // Kyverno policies Restrict-ref Environment.
        await db.KyvernoPolicies.Where(k => k.TenantId == id).ExecuteDeleteAsync(ct);
        // Ticket links: the far end is NO ACTION (SQL Server will not take two cascade paths
        // into one table), so they go before the customers whose tickets they join.
        await db.TicketLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);

        // What is written on a ticket — drafts, attachments, notifications about it, who is looking
        // at it, highlights, issue links — carries the tenant it was written in as a column of its
        // own. A move now rewrites those rows to the tenant the ticket goes to (TicketService.MoveAsync),
        // but a ticket moved before that still has rows with OUR tenant on them. So they are deleted
        // by their ticket: the ones on a ticket that is going, plus the ones that belong to no ticket
        // at all (a draft of a new ticket, a notification about nothing in particular). A ticket
        // that now lives elsewhere keeps them.
        await db.TicketDrafts
            .Where(d => (d.TicketId == null && d.TenantId == id) || d.Ticket!.TenantId == id)
            .ExecuteDeleteAsync(ct);
        // The attachment objects in the bucket are the tenant's own storage and are left there, as
        // every other purge leaves infrastructure. That includes the bytes of a ticket moved away:
        // its attachment rows go with it, the objects never did, and the storage link to them goes
        // with us below — so the other tenant still sees each file's name and size, not its content.
        await db.TicketAttachments
            .Where(a => (a.TicketId == null && a.TenantId == id) || a.Ticket!.TenantId == id)
            .ExecuteDeleteAsync(ct);
        await db.SupportAttachmentSettings.Where(s => s.TenantId == id).ExecuteDeleteAsync(ct);
        await db.UserNotifications
            .Where(n => (n.TicketId == null && n.TenantId == id) || n.Ticket!.TenantId == id)
            .ExecuteDeleteAsync(ct);
        await db.NotificationPreferences.Where(p => p.TenantId == id).ExecuteDeleteAsync(ct);
        await db.NotificationCursors.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        await db.OutOfOffices.Where(o => o.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TicketPresences.Where(p => p.Ticket.TenantId == id).ExecuteDeleteAsync(ct);
        await db.CalendarFeeds.Where(f => f.TenantId == id).ExecuteDeleteAsync(ct);
        // Phase 6: highlights (on a ticket's event) and issue links, then the trackers, which take
        // their vaulted tokens with them.
        await db.TicketHighlights.Where(h => h.Event.Ticket.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TicketIssueLinks.Where(l => l.Ticket.TenantId == id).ExecuteDeleteAsync(ct);
        await db.IssueTrackers.Where(t => t.TenantId == id).ExecuteDeleteAsync(ct);
        // The customers take their tickets with them, but some things that point AT a ticket do
        // not go in the same breath. An external ticket link belongs to the ticket AND to its
        // bridge connection (Restrict), and both are about to cascade from the customer — so the
        // links go first. Unlike the rows above, these go by OUR tenant even on a ticket that has
        // moved away: the link is to our bridge connection, which goes with us, and the link holds
        // our tenant by a cascading key besides. Time entries and inbound mail name a ticket by an
        // optional Restrict link; it is cleared, which also keeps another tenant's record that
        // named one of these tickets. An on-call shift covered by one of the customer's
        // subconsultants is in the same position.
        await db.ExternalTicketLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);
        await db.TimeEntries.Where(e => e.Ticket!.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.TicketId, (Guid?)null), ct);
        await db.InboundMailMessages.Where(m => m.Ticket!.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.TicketId, (Guid?)null), ct);
        await db.OnCallShifts.Where(s => s.Subconsultant!.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SubconsultantId, (Guid?)null), ct);

        // Customers → cascades git creds/policies and environment memberships that
        // Restrict-ref Environment.
        await db.Customers.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);

        // Clusters → cascades components, routes, incidents, managed DB clusters, and the
        // encrypted kubeconfig secrets. Inside that cascade a few rows are reached by two paths,
        // one of them Restrict, and the outcome would depend on which path the database follows
        // first; those, and the storage links that point at a component, are cleared first by the
        // same step a single cluster's unregister uses.
        IQueryable<Guid> tenantClusterIds = db.KubernetesClusters.Where(c => c.TenantId == id).Select(c => c.Id);
        await ClearClusterReferencesAsync(db, tenantClusterIds, tenantComponentIds, ct);
        await db.KubernetesClusters.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);
        // Memberships Restrict-ref Role; clear before the roles cascade with the tenant.
        await db.TenantMemberships.Where(m => m.TenantId == id).ExecuteDeleteAsync(ct);

        // The last diamonds sit inside the tenant's own cascade: a group mapping holds its role
        // by Restrict while both cascade from the tenant, a trusted git host points at a
        // repository, and a storage link is pointed at by vaulted secrets and points at an
        // OpenStack connection. Each goes, or lets go, before the tenant row.
        await db.ExternalGroupMappings.Where(m => m.TenantId == id).ExecuteDeleteAsync(ct);
        await db.GitKnownHosts.Where(h => h.TenantId == id).ExecuteDeleteAsync(ct);
        await db.VaultSecrets.Where(v => v.StorageLink!.TenantId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.StorageLinkId, (Guid?)null), ct);
        await db.StorageLinks.Where(l => l.TenantId == id).ExecuteDeleteAsync(ct);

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

    // --- Unregistering a Kubernetes cluster ---

    /// <summary>
    /// Before anyone confirms an unregister, the page asks what it would mean: which deployment
    /// records still target the cluster (and so would have to go with it), which apps on other
    /// clusters would lose their link to a service on it, and whether anything refuses it
    /// outright. Read-only. Null when the cluster is not this tenant's, or is gone.
    /// </summary>
    public async Task<ClusterUnregisterPlan?> GetClusterUnregisterPlanAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        bool registered = await db.KubernetesClusters.AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct);

        if (!registered)
        {
            return null;
        }

        // The components are Catalog's, so they are asked of Catalog: this cluster's, because a
        // Keycloak realm or Harbor project on one of them is a link the plan has to list, and the
        // tenant's others, so a Keycloak elsewhere can be named by the cluster it runs on.
        TenantComponents components = await TenantComponentsAsync(tenantId, clusterId, ct);

        PlanReading reading = await PlanClusterUnregisterAsync(db, tenantId, clusterId, components, ct);
        return reading.Plan;
    }

    /// <summary>
    /// The tenant's components as Catalog knows them: the ids of those on the cluster being
    /// unregistered, and which cluster every one of them runs on, by name.
    /// </summary>
    private sealed record TenantComponents(IReadOnlyList<Guid> OnThisCluster, IReadOnlyDictionary<Guid, string> ClusterNameOf);

    private async Task<TenantComponents> TenantComponentsAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        IReadOnlyList<EntKube.Contracts.Catalog.InstalledComponent> all = await catalog.GetComponentsForTenantAsync(tenantId, ct);
        List<Guid> here = [.. all.Where(c => c.ClusterId == clusterId).Select(c => c.Id)];
        Dictionary<Guid, string> clusterNameOf = all.ToDictionary(c => c.Id, c => c.ClusterName);

        return new TenantComponents(here, clusterNameOf);
    }

    /// <summary>
    /// Somebody wants EntKube to forget a cluster. Unregistering removes EntKube's records of it —
    /// its kubeconfig, components, routes, the data services on it — and never touches the cluster
    /// itself: no Helm uninstall, no kubectl. The cluster keeps running and serving traffic.
    ///
    /// <para>Two kinds of record go with the cluster that the person may not expect, so each goes
    /// only when they confirmed it: the deployment records that target the cluster (they hold it by
    /// a Restrict key, and before this the delete simply crashed on them), and the links that apps
    /// have to a service here — a deployment elsewhere bound to a database, cache, broker, Kafka,
    /// Elasticsearch or Keycloak realm here, an app's allowance to use a database or cache here, a
    /// Keycloak realm or Harbor project here linked to an app — which the database would otherwise
    /// take along unseen. <paramref name="confirmedRemovals"/> must name every one of them, exactly
    /// as the plan listed them; one that appeared after the dialog opened refuses the unregister
    /// again rather than going unseen. Removing them needs Deployments: Manage as well as
    /// Clusters: Manage; that is the page's question to ask before it passes the list. Storage
    /// links survive an unregister (only their "provisioned from" pointer is cleared), so no
    /// storage binding is among them.</para>
    ///
    /// <para>The settings filed against the cluster go with it, listed but not confirmed one by
    /// one: maintenance windows and alert routing rules (the database would set their cluster to
    /// null, and to everything that reads them that means every cluster), and what names the
    /// cluster by id alone — synthetic checks, objectives, telemetry alert rules, mesh mTLS
    /// postures, trust bundles, certificate distributions. A RUM site stays and loses its link.
    /// The vault secrets that synced to the cluster stop syncing, and the plan says how many.</para>
    ///
    /// <para>Some things refuse it whatever was confirmed: a just-in-time grant whose access may
    /// still be on the cluster, a VPN tunnel the cluster takes part in, an Elasticsearch cluster
    /// elsewhere that searches one here, a Keycloak or Harbor elsewhere that keeps its data in a
    /// database here, an OpenStack connection that routes its traffic through the cluster, and
    /// another tenant's app using a service here. Each would be left
    /// configured with nothing in EntKube able to undo it, or is not this tenant's to remove, so
    /// the person is told to deal with it first.</para>
    ///
    /// <para>What was removed, and by whom, is written to the audit trail. The removed deployments'
    /// own audit history is kept, no longer attached to a deployment that does not exist but
    /// still naming it in its text.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose cluster. ⚠️ This is the registration EntKube reaches the cluster through —
    /// removing the row does not touch the cluster itself, which is worse than it sounds: the
    /// cluster keeps running and serving traffic with nothing left that can manage it.
    /// </param>
    /// <param name="confirmedRemovals">
    /// The deployment records and links the person agreed to remove, exactly as the plan listed
    /// them (<see cref="ClusterUnregisterPlan.RemovalIds"/>). Null means they did not opt in.
    /// </param>
    /// <param name="performedBy">Who is unregistering it, for the audit trail.</param>
    public async Task<ClusterUnregisterResult> UnregisterClusterAsync(
        Guid tenantId, Guid id, IReadOnlyCollection<Guid>? confirmedRemovals = null, string? performedBy = null, CancellationToken ct = default)
    {
        using ApplicationDbContext db = dbFactory.CreateDbContext();

        // First, is this the tenant's cluster at all? A cluster of another tenant is answered
        // exactly like one that does not exist.
        string? clusterName = await db.KubernetesClusters
            .Where(c => c.Id == id && c.TenantId == tenantId)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(ct);

        if (clusterName is null)
        {
            return ClusterUnregisterResult.NotFound();
        }

        // The tenant's components, asked of Catalog — the module that owns them — before the
        // transaction opens. A few rows of other modules point at this cluster's, and must let go
        // first; Catalog's own connection cannot join our transaction.
        TenantComponents components = await TenantComponentsAsync(tenantId, id, ct);
        List<Guid> componentIds = [.. components.OnThisCluster];
        ClusterUnregisterPlan plan = ClusterUnregisterPlan.Empty;

        try
        {
            // Everything from here happens in one serializable transaction, and the plan is read
            // inside it, so what we decide on is what we delete: if somebody adds a deployment, a
            // link or a grant between our reading and our deleting, the database aborts one of us
            // rather than letting the delete take it along unseen. Reading the plan is inside the
            // try too — on Postgres a conflict can surface at any statement, reads included.
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
                await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);

            PlanReading reading = await PlanClusterUnregisterAsync(db, tenantId, id, components, ct);
            plan = reading.Plan;

            // The components were read before the transaction, from Catalog. If the set changed
            // since — a Keycloak installed a moment ago — its realms and their apps' links are not
            // in the plan, so we refuse and let the person look again rather than delete them unseen.
            // ⚠️ This narrows the window; it does not close it. Catalog answers on its own
            // connection, outside this transaction, so it takes no locks here, and the plan's
            // realm and binding queries only lock the components it already knew. A component
            // installed after this check and before the cluster's DELETE could still have its
            // realms and its apps' bindings cascade away unseen. Reading ClusterComponents through
            // our own context would close it, and is what CatalogContractAdoptionTests forbids.
            HashSet<Guid> componentsNow = [.. (await catalog.GetComponentsForClusterAsync(tenantId, id, ct)).Select(c => c.Id)];

            if (!componentsNow.SetEquals(componentIds))
            {
                return ClusterUnregisterResult.ComponentsChanged(plan);
            }

            // Anything that refuses the unregister outright is reported, and nothing is touched.
            if (plan.Blockers.Count > 0)
            {
                return ClusterUnregisterResult.Blocked(plan);
            }

            // Deployment records go only with the person's explicit say-so, and only the ones they
            // saw. If any deployment is not on their list — they never opted in, or one arrived
            // after the dialog opened — we refuse with the fresh list instead.
            bool everyDeploymentConfirmed = plan.Deployments.All(
                d => confirmedRemovals is not null && confirmedRemovals.Contains(d.Id));

            if (!everyDeploymentConfirmed)
            {
                return ClusterUnregisterResult.DeploymentsTargetIt(plan);
            }

            // The same for the apps that would lose their link to a service here.
            bool everyLinkConfirmed = plan.LinksFromElsewhere.All(
                l => confirmedRemovals is not null && confirmedRemovals.Contains(l.Id));

            if (!everyLinkConfirmed)
            {
                return ClusterUnregisterResult.LinksFromElsewhere(plan);
            }

            // The removed deployments' audit history stays. Their events would go with them by
            // cascade; letting go of the deployment keeps them in the trail. An event's only key
            // to what it was about is that deployment, so before the key goes, the event is told
            // in its own words which deployment it was: id, app, environment and name.
            foreach (DeploymentOnCluster deployment in plan.Deployments)
            {
                string attribution = Shorten(
                    $"Deployment {deployment.AppName}/{deployment.EnvironmentName}/{deployment.DeploymentName} ({deployment.Id}), " +
                    "removed when its cluster was unregistered. ", 400);

                await db.AuditEvents.Where(e => e.DeploymentId == deployment.Id)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(e => e.Details, e => (attribution + (e.Details ?? "")).Substring(0, AuditDetailsLength))
                        .SetProperty(e => e.DeploymentId, (Guid?)null), ct);
            }

            // And the unregister itself goes into the trail: who, which cluster, and what went
            // with it. Written in this transaction, so a failed unregister leaves no record of success.
            db.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(),
                Action = "UnregisterCluster",
                ResourceKind = "KubernetesCluster",
                ResourceName = clusterName,
                Details = DescribeUnregister(tenantId, id, plan),
                PerformedBy = performedBy,
                OccurredAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);

            // The confirmed deployment records go next. Their own records go with them by
            // cascade: routes, bindings, manifests, rollouts, health snapshots. A deployment's
            // resource tree is flattened first, because a database that checks row by row trips
            // on a parent resource deleted before its child.
            List<Guid> deploymentIds = [.. plan.Deployments.Select(d => d.Id)];

            if (deploymentIds.Count > 0)
            {
                await db.DeploymentResources.Where(r => deploymentIds.Contains(r.DeploymentId))
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.ParentResourceId, (Guid?)null), ct);
                await db.AppDeployments.Where(d => deploymentIds.Contains(d.Id)).ExecuteDeleteAsync(ct);
            }

            // The just-in-time grants the plan found to be history — denied, lapsed, or ended and
            // torn down. Only those: a grant that appeared since was never judged, so it is left
            // to hold the cluster, and the delete below fails rather than forget live access.
            List<Guid> historicalGrantIds = [.. reading.HistoricalGrantIds];
            await db.JitGrants.Where(g => historicalGrantIds.Contains(g.Id)).ExecuteDeleteAsync(ct);

            // The references inside the cluster's own cascade that would trip it, the settings
            // filed against it that would otherwise point at nothing or widen to every cluster,
            // and the sync of vault secrets that targeted it — then the cluster
            // row itself, which takes its components, routes, data services, kubeconfig — and the
            // confirmed links of apps to those services — with it.
            IQueryable<Guid> thisCluster = db.KubernetesClusters.Where(c => c.Id == id).Select(c => c.Id);
            await ClearClusterReferencesAsync(db, thisCluster, componentIds, ct);
            await db.KubernetesClusters.Where(c => c.Id == id && c.TenantId == tenantId).ExecuteDeleteAsync(ct);

            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
        {
            // A reference nobody mapped yet, or a concurrent change the serializable transaction
            // would not let through. The transaction rolls back, nothing is half-deleted, and the
            // person is told what happened instead of seeing the page crash.
            return ClusterUnregisterResult.FromDatabaseRefusal(plan, ex);
        }

        return ClusterUnregisterResult.Unregistered(plan);
    }

    /// <summary>The audit trail's text column holds this many characters; Postgres and SQL Server refuse more.</summary>
    private const int AuditDetailsLength = 1000;

    /// <summary>Text cut to fit a column, with an ellipsis where it was cut.</summary>
    private static string Shorten(string text, int length) =>
        text.Length <= length ? text : string.Concat(text.AsSpan(0, length - 1), "…");

    /// <summary>The audit trail's account of an unregister: the cluster, and each record that went with it.</summary>
    private static string DescribeUnregister(Guid tenantId, Guid clusterId, ClusterUnregisterPlan plan)
    {
        string deployments = plan.Deployments.Count == 0
            ? "none"
            : string.Join("; ", plan.Deployments.Select(d => $"{d.AppName}/{d.EnvironmentName}/{d.DeploymentName} ({d.Id})"));
        string links = plan.LinksFromElsewhere.Count == 0
            ? "none"
            : string.Join("; ", plan.LinksFromElsewhere.Select(l => $"{l.AppName}/{l.EnvironmentName}/{l.DeploymentName ?? l.AppWideLink} to {l.Service} ({l.Id})"));

        // This tenant's settings by name, another tenant's as a count — the same rule as the dialog.
        string settings = plan.ClusterSettings.Count == 0 ? "none" : string.Join("; ", plan.ClusterSettings);

        if (plan.OtherTenantsInWords.Length > 0)
        {
            settings += $" (and {plan.OtherTenantsInWords})";
        }

        // The vault secrets that stop syncing: this tenant's, and another tenant's as a count.
        string vaultSecrets = plan.VaultSecretsThatStopSyncing.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (plan.OtherTenantsVaultSecretsThatStopSyncing > 0)
        {
            vaultSecrets += $" (and {plan.OtherTenantsVaultSecretsThatStopSyncing} of another tenant)";
        }

        // The column holds a thousand characters; a cluster with many deployments says less
        // rather than failing the unregister for want of room.
        return Shorten(
            $"Cluster {clusterId} of tenant {tenantId} unregistered; nothing on the cluster was touched. " +
            $"Deployment records removed: {deployments}. Links of apps removed: {links}. " +
            $"Settings for the cluster removed: {settings}. " +
            $"Vault secrets that stop syncing to Kubernetes: {vaultSecrets}.",
            AuditDetailsLength);
    }

    /// <summary>
    /// What the plan reading found: the plan the person sees, and the just-in-time grants it judged
    /// to be history — the only ones the unregister may delete.
    /// </summary>
    private sealed record PlanReading(ClusterUnregisterPlan Plan, IReadOnlyList<Guid> HistoricalGrantIds);

    /// <summary>
    /// Works out what unregistering one cluster would mean, inside whatever transaction the caller
    /// holds: the deployment records it would take along, the links of apps elsewhere it would
    /// break, and what refuses it outright.
    /// </summary>
    private static async Task<PlanReading> PlanClusterUnregisterAsync(
        ApplicationDbContext db, Guid tenantId, Guid clusterId, TenantComponents components, CancellationToken ct)
    {
        IReadOnlyCollection<Guid> componentIds = components.OnThisCluster;

        // The deployments that target the cluster, and then their descendants: an app-of-apps
        // child is a Cascade of its parent, so the database would take it along even when it
        // targets another cluster. Listing it is the difference between knowing and finding out.
        List<Guid> frontier = await db.AppDeployments.Where(d => d.ClusterId == clusterId).Select(d => d.Id).ToListAsync(ct);
        HashSet<Guid> affected = [.. frontier];

        while (frontier.Count > 0)
        {
            // One generation down: the children of the deployments found so far. A child already
            // seen is not followed again, so a tangled tree cannot loop.
            List<Guid> parents = frontier;
            List<Guid> children = await db.AppDeployments
                .Where(d => d.ParentDeploymentId != null && parents.Contains(d.ParentDeploymentId.Value))
                .Select(d => d.Id)
                .ToListAsync(ct);

            frontier = [];

            foreach (Guid childId in children)
            {
                if (affected.Add(childId))
                {
                    frontier.Add(childId);
                }
            }
        }

        List<Guid> affectedIds = [.. affected];
        List<DeploymentOnCluster> deployments = await db.AppDeployments
            .Where(d => affectedIds.Contains(d.Id))
            .OrderBy(d => d.App.Name).ThenBy(d => d.Environment.Name).ThenBy(d => d.Name)
            .Select(d => new DeploymentOnCluster(
                d.Id, d.App.Name, d.Environment.Name, d.Name,
                d.ClusterId == clusterId ? null : d.Cluster.Name))
            .ToListAsync(ct);

        List<string> blockers = [];

        // A just-in-time grant that is waiting for a decision, or was approved and has not been
        // torn down, may have a Role and RoleBinding live on the cluster — or be about to. Once
        // EntKube forgets the cluster nothing can revoke them. Status is derived from timestamps,
        // so we ask each grant rather than the database. Every other grant is history, and goes
        // with the cluster.
        DateTime now = DateTime.UtcNow;
        List<JitGrant> grants = await db.JitGrants.AsNoTracking()
            .Include(g => g.App)
            .Where(g => g.KubernetesClusterId == clusterId)
            .ToListAsync(ct);
        List<Guid> historicalGrantIds = [];

        foreach (JitGrant grant in grants)
        {
            JitGrantStatus status = grant.StatusAt(now);
            bool ended = grant.RevokedAt is not null || grant.DeniedAt is not null || grant.TornDownAt is not null;
            bool mayHaveAccessOnTheCluster = !ended && (status == JitGrantStatus.Pending || grant.ApprovedAt is not null);

            if (!mayHaveAccessOnTheCluster)
            {
                historicalGrantIds.Add(grant.Id);
                continue;
            }

            // A request nobody has decided on has no access to revoke yet: an approver denies it,
            // or the requester withdraws it. An approved one is revoked, which takes its access
            // off the cluster while EntKube can still reach it.
            string instruction = status == JitGrantStatus.Pending
                ? "Deny or withdraw the request first."
                : "Revoke it first, so its access is removed from the cluster while EntKube can still reach it.";

            blockers.Add(
                $"Just-in-time access for {grant.RequestedBy} to {grant.App.Name} ({grant.Namespace}) is {status.ToString().ToLowerInvariant()}. " +
                instruction);
        }

        // A VPN tunnel the cluster takes part in — as a gateway, or a mesh member or broker. The
        // tunnel's configuration would be left pointing at a cluster EntKube no longer manages.
        List<string> tunnels = await db.VpnLocalEndpoints
            .Where(e => e.ClusterId == clusterId)
            .Select(e => e.Tunnel.Name)
            .Distinct()
            .ToListAsync(ct);

        foreach (string tunnel in tunnels)
        {
            blockers.Add($"This cluster is part of the VPN tunnel \"{tunnel}\". Remove it from that tunnel first.");
        }

        // An Elasticsearch cluster on ANOTHER Kubernetes cluster that searches one here as a
        // remote. That configuration lives on the other cluster, so it is removed there first.
        // Links between two Elasticsearch clusters both on this cluster simply go with it.
        List<SearchedFromElsewhere> remoteLinks = await db.ElasticsearchRemoteLinks
            .Where(l => l.RemoteCluster.KubernetesClusterId == clusterId && l.LocalCluster.KubernetesClusterId != clusterId)
            .Select(l => new SearchedFromElsewhere(l.Alias, l.LocalCluster.Name, l.RemoteCluster.Name))
            .ToListAsync(ct);

        foreach (SearchedFromElsewhere link in remoteLinks)
        {
            blockers.Add(
                $"Elasticsearch \"{link.Local}\" on another cluster searches \"{link.Remote}\" here as the remote \"{link.Alias}\". " +
                "Remove that remote link first.");
        }

        // A Keycloak or Harbor on ANOTHER cluster that keeps its own data in a database here. The
        // database goes with this cluster and the component's pointer to it would quietly be
        // cleared — EntKube would stop writing its database settings. That is a dependency to
        // move, not a link to remove, so it refuses the unregister. Another tenant's is counted,
        // never named.
        (List<string> databaseUsers, int othersDatabaseUsers) =
            await FindComponentsElsewhereOnADatabaseHereAsync(db, tenantId, clusterId, components, ct);
        blockers.AddRange(databaseUsers);

        if (othersDatabaseUsers > 0)
        {
            blockers.Add(
                "A Keycloak or Harbor of another tenant keeps its data in a database on this cluster. " +
                "That is not this tenant's to change, so the cluster cannot be unregistered from here.");
        }

        // The apps that use a service here. Ours are listed for the person to confirm; another
        // tenant's are not ours to remove, nor to name, so they refuse the unregister.
        (List<ServiceLinkFromElsewhere> links, int othersLinks) =
            await FindLinksFromElsewhereAsync(db, tenantId, clusterId, componentIds, affected, ct);

        if (othersLinks > 0)
        {
            blockers.Add(
                $"{(othersLinks == 1 ? "An app" : $"{othersLinks} apps")} of another tenant {(othersLinks == 1 ? "uses" : "use")} a service on this cluster. " +
                "That is not this tenant's to remove, so the cluster cannot be unregistered from here.");
        }

        // An OpenStack connection can send its API traffic through an egress relay on this
        // cluster. Without the cluster the route points at nothing, and clearing it would send
        // the traffic straight out of the EntKube server instead — from an address the provider
        // may not allow. Which way it goes instead is the person's call, so it refuses. Another
        // tenant's connection is counted, never named.
        List<NamedFor> routedConnections = await db.OpenStackConnections
            .Where(c => c.RouteViaClusterId == clusterId)
            .Select(c => new NamedFor(c.TenantId, c.Name))
            .ToListAsync(ct);

        foreach (NamedFor connection in routedConnections.Where(c => c.TenantId == tenantId))
        {
            blockers.Add(
                $"The OpenStack connection \"{connection.Name}\" routes its API traffic through this cluster. " +
                "Choose another route for it first.");
        }

        int othersRoutedConnections = routedConnections.Count(c => c.TenantId != tenantId);

        if (othersRoutedConnections > 0)
        {
            blockers.Add(
                "An OpenStack connection of another tenant routes its API traffic through this cluster. " +
                "That is not this tenant's to change, so the cluster cannot be unregistered from here.");
        }

        // The settings filed against this cluster, which go with it rather than outliving it.
        // This tenant's are named; another tenant's are only counted — those that go apart from
        // their RUM sites, which stay and only lose the link.
        ClusterSettingsFound settings = await FindClusterSettingsAsync(db, tenantId, clusterId, ct);

        // The vault secrets that sync to the cluster. Their sync is turned off rather than left
        // without a target, whichever tenant's they are, and the person is told how many: this
        // tenant's, and another tenant's as a separate count.
        List<Guid> syncingOwners = await db.VaultSecrets
            .Where(s => s.SyncToKubernetes
                        && s.KubernetesClusterId == clusterId
                        && s.OwnerClusterId != clusterId)
            .Select(s => s.Vault.TenantId)
            .ToListAsync(ct);

        ClusterUnregisterPlan plan = new(deployments, blockers, links)
        {
            ClusterSettings = settings.Ours,
            OtherTenantsClusterSettings = settings.OthersRemoved,
            OtherTenantsRumSitesUnlinked = settings.OthersRumSitesUnlinked,
            VaultSecretsThatStopSyncing = syncingOwners.Count(owner => owner == tenantId),
            OtherTenantsVaultSecretsThatStopSyncing = syncingOwners.Count(owner => owner != tenantId),
        };
        return new PlanReading(plan, historicalGrantIds);
    }

    /// <summary>A row that names a cluster, with whose it is and what it is called.</summary>
    private sealed record NamedFor(Guid TenantId, string Name);

    /// <summary>
    /// The settings filed against one cluster, in words: this tenant's by name, another
    /// tenant's as a bare count. Both go with the cluster (see
    /// <see cref="ClearClusterReferencesAsync"/>); only the naming is the tenant's business.
    ///
    /// <para>Two kinds hold the cluster by a set-null key, and to everything that reads them no
    /// cluster means every cluster: maintenance windows and alert routing rules. The rest name
    /// it by id with no key at all, so the database would leave them pointing at nothing: a
    /// synthetic check (its incident is filed on the cluster, and a missing cluster makes the
    /// database refuse that incident, so its alert would never fire again), a service level
    /// objective, a telemetry alert rule pinned to the cluster (with no cluster it would evaluate
    /// every one), the cluster's mesh mTLS postures, trust bundles and certificate distributions.
    /// A RUM site is the customer's front end and stays; it only loses its link, which to its
    /// readers means "no cluster to cross-link traces to" and widens nothing.</para>
    ///
    /// <para>A rule that a check or an objective keeps for itself goes with its owner and is not
    /// listed twice.</para>
    ///
    /// <para>And a blueprint rollout of this tenant's that has yet to reach the cluster: its
    /// pending step for it is skipped, so the rollout carries on with the clusters that remain
    /// rather than failing on one that is gone.</para>
    /// </summary>
    private static async Task<ClusterSettingsFound> FindClusterSettingsAsync(
        ApplicationDbContext db, Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        List<NamedFor> found = [];

        found.AddRange(await db.MaintenanceWindows
            .Where(w => w.ClusterId == clusterId)
            .OrderBy(w => w.StartsAt)
            .Select(w => new NamedFor(w.TenantId, "maintenance window \"" + w.Title + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.AlertRoutingRules
            .Where(r => r.MatchClusterId == clusterId)
            .OrderBy(r => r.Name)
            .Select(r => new NamedFor(r.TenantId, "alert routing rule \"" + r.Name + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.SyntheticChecks
            .Where(c => c.ClusterId == clusterId)
            .OrderBy(c => c.Name)
            .Select(c => new NamedFor(c.TenantId, "synthetic check \"" + c.Name + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.ServiceLevelObjectives
            .Where(s => s.ClusterId == clusterId)
            .OrderBy(s => s.Name)
            .Select(s => new NamedFor(s.TenantId, "service level objective \"" + s.Name + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.TelemetryAlertRules
            .Where(r => r.ClusterId == clusterId && r.CheckId == null && r.SloId == null)
            .OrderBy(r => r.Name)
            .Select(r => new NamedFor(r.TenantId, "telemetry alert rule \"" + r.Name + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.MeshMtlsPolicies
            .Where(p => p.ClusterId == clusterId)
            .OrderBy(p => p.Namespace)
            .Select(p => new NamedFor(p.TenantId, "mesh mTLS posture for namespace \"" + p.Namespace + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.CaTrustBundles
            .Where(b => b.ClusterId == clusterId)
            .OrderBy(b => b.Name)
            .Select(b => new NamedFor(b.TenantId, "trust bundle \"" + b.Name + "\""))
            .ToListAsync(ct));
        found.AddRange(await db.CertificateDistributions
            .Where(d => d.ClusterId == clusterId)
            .OrderBy(d => d.Name)
            .Select(d => new NamedFor(d.TenantId, "certificate distribution \"" + d.Name + "\""))
            .ToListAsync(ct));

        List<string> ours = [.. found.Where(f => f.TenantId == tenantId).Select(f => f.Name)];
        int othersRemoved = found.Count(f => f.TenantId != tenantId);

        // RUM sites stay and only lose their link, so another tenant's are counted apart from
        // what of theirs is removed. This tenant's are named with what happens to them.
        List<NamedFor> rumSites = await db.RumSites
            .Where(s => s.ClusterId == clusterId)
            .OrderBy(s => s.Name)
            .Select(s => new NamedFor(s.TenantId, "RUM site \"" + s.Name + "\" (kept, without its link to this cluster)"))
            .ToListAsync(ct);
        ours.AddRange(rumSites.Where(r => r.TenantId == tenantId).Select(r => r.Name));
        int othersRumSites = rumSites.Count(r => r.TenantId != tenantId);

        // The rollouts still to reach the cluster. A rollout only ever targets its own tenant's
        // clusters, so these are this tenant's; they are named, not removed — their step for this
        // cluster is skipped.
        ours.AddRange(await db.BlueprintRolloutTargets
            .Where(t => t.ClusterId == clusterId
                        && t.Status == RolloutTargetStatus.Pending
                        && t.Rollout.Status == RolloutStatus.InProgress
                        && t.Rollout.Blueprint.TenantId == tenantId)
            .OrderBy(t => t.Rollout.CreatedAt)
            .Select(t => "rollout of blueprint \"" + t.Rollout.BlueprintName + "\" (its pending step for this cluster is skipped)")
            .ToListAsync(ct));

        return new ClusterSettingsFound(ours, othersRemoved, othersRumSites);
    }

    /// <summary>
    /// The settings filed against a cluster: this tenant's in words, how many of another tenant's
    /// go with it, and how many of another tenant's RUM sites stay and lose their link.
    /// </summary>
    private sealed record ClusterSettingsFound(List<string> Ours, int OthersRemoved, int OthersRumSitesUnlinked);

    /// <summary>A Keycloak or Harbor whose data lives in a database on the cluster, and whose it is.</summary>
    private sealed record DatabaseUseElsewhere(string Kind, Guid OwnerTenantId, Guid? ComponentId, string? DisplayName, string DatabaseName);

    /// <summary>
    /// The Keycloaks and Harbors on other clusters — or on none — that keep their data in a
    /// PostgreSQL database on this cluster. Returns a blocker in words for each of this tenant's,
    /// and a bare count of another tenant's.
    /// </summary>
    private static async Task<(List<string> Blockers, int Others)> FindComponentsElsewhereOnADatabaseHereAsync(
        ApplicationDbContext db, Guid tenantId, Guid clusterId, TenantComponents components, CancellationToken ct)
    {
        List<Guid?> here = [.. components.OnThisCluster.Select(c => (Guid?)c)];
        List<DatabaseUseElsewhere> uses = [];

        // Keycloak can use a CloudNativePG database or a registered PostgreSQL one.
        uses.AddRange(await db.KeycloakComponentConfigs
            .Where(k => !here.Contains(k.ClusterComponentId) && k.CnpgDatabase!.CnpgCluster.KubernetesClusterId == clusterId)
            .Select(k => new DatabaseUseElsewhere("Keycloak", k.TenantId, k.ClusterComponentId, k.DisplayName, k.CnpgDatabase!.Name))
            .ToListAsync(ct));
        uses.AddRange(await db.KeycloakComponentConfigs
            .Where(k => !here.Contains(k.ClusterComponentId)
                && k.RegisteredPostgresDatabase!.RegisteredPostgresInstance.KubernetesClusterId == clusterId)
            .Select(k => new DatabaseUseElsewhere("Keycloak", k.TenantId, k.ClusterComponentId, k.DisplayName, k.RegisteredPostgresDatabase!.Name))
            .ToListAsync(ct));

        // Harbor uses a CloudNativePG database.
        uses.AddRange(await db.HarborComponentConfigs
            .Where(h => !here.Contains((Guid?)h.ClusterComponentId) && h.CnpgDatabase!.CnpgCluster.KubernetesClusterId == clusterId)
            .Select(h => new DatabaseUseElsewhere("Harbor", h.TenantId, (Guid?)h.ClusterComponentId, null, h.CnpgDatabase!.Name))
            .ToListAsync(ct));

        List<string> blockers = [];
        int others = 0;

        foreach (DatabaseUseElsewhere use in uses)
        {
            if (use.OwnerTenantId != tenantId)
            {
                others++;
                continue;
            }

            // Named by the cluster it runs on, which is how the person finds it; by its own name
            // when Catalog does not know its component.
            string who = use.ComponentId is Guid componentId && components.ClusterNameOf.TryGetValue(componentId, out string? cluster)
                ? $"{use.Kind} on {cluster}"
                : $"{use.Kind} \"{use.DisplayName ?? use.Kind}\"";

            blockers.Add($"{who} uses the database \"{use.DatabaseName}\" on this cluster. Move it to another database first.");
        }

        return (blockers, others);
    }

    /// <summary>An Elasticsearch cluster elsewhere (<c>Local</c>) searching one here (<c>Remote</c>) as <c>Alias</c>.</summary>
    private sealed record SearchedFromElsewhere(string Alias, string Local, string Remote);

    /// <summary>A deployment's link to a service on the cluster: the link row, the deployment, and the service in words.</summary>
    private sealed record ServiceUse(Guid LinkId, Guid DeploymentId, string Service);

    /// <summary>An app's allowance to use a service on the cluster, with the app and environment it is for.</summary>
    private sealed record ServiceAllowance(Guid LinkId, Guid AppId, Guid EnvironmentId, Guid OwnerTenantId, string AppName, string EnvironmentName, string Service);

    /// <summary>A realm or registry project on the cluster linked to an app: the row, whose app, and the service in words.</summary>
    private sealed record AppLinkHere(Guid LinkId, Guid OwnerTenantId, string AppName, string Service);

    /// <summary>Where a deployment runs and whose it is.</summary>
    private sealed record DeploymentPlace(Guid Id, Guid AppId, Guid EnvironmentId, Guid OwnerTenantId, string AppName, string EnvironmentName, string Name, string ClusterName);

    /// <summary>
    /// The data services on a cluster go with it — and so does every link an app has to one of
    /// them, wherever that app runs. This finds the bindings of deployments that are NOT already
    /// going with the cluster (those are listed as deployments) to a database, cache, broker,
    /// Kafka, Elasticsearch or Keycloak realm here; and the links that belong to an app rather
    /// than one deployment — its allowance to use a database or cache here, and a Keycloak realm
    /// or Harbor project here linked to it. The app stays whatever happens to its deployments, so
    /// those are always listed.
    ///
    /// <para>Storage is not among them: a storage link provisioned from a component here belongs
    /// to its environment and survives the unregister — only its "provisioned from" pointer is
    /// cleared — so no app's storage binding is lost.</para>
    ///
    /// <para>Returns this tenant's links, named for the dialog, and a bare count of another
    /// tenant's, which are never named.</para>
    /// </summary>
    private static async Task<(List<ServiceLinkFromElsewhere> Links, int OthersLinks)> FindLinksFromElsewhereAsync(
        ApplicationDbContext db, Guid tenantId, Guid clusterId, IReadOnlyCollection<Guid> componentIds,
        IReadOnlySet<Guid> deploymentsGoingAnyway, CancellationToken ct)
    {
        List<Guid?> components = componentIds.Select(c => (Guid?)c).ToList();

        // Each kind of binding, by the service it points at, wherever on the cluster that service sits.
        List<ServiceUse> uses = [];
        uses.AddRange(await db.DatabaseBindings
            .Where(b => b.CnpgDatabase!.CnpgCluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "PostgreSQL database \"" + b.CnpgDatabase!.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.DatabaseBindings
            .Where(b => b.RegisteredPostgresDatabase!.RegisteredPostgresInstance.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "PostgreSQL database \"" + b.RegisteredPostgresDatabase!.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.DatabaseBindings
            .Where(b => b.MongoDatabase!.MongoCluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "MongoDB database \"" + b.MongoDatabase!.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.CacheBindings
            .Where(b => b.RedisCluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "Redis \"" + b.RedisCluster.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.MessagingBindings
            .Where(b => b.Cluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "RabbitMQ \"" + b.Cluster.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.KafkaBindings
            .Where(b => b.KafkaCluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "Kafka \"" + b.KafkaCluster.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.ElasticsearchBindings
            .Where(b => b.ElasticsearchCluster.KubernetesClusterId == clusterId
                || b.ElasticsearchUser.ElasticsearchCluster.KubernetesClusterId == clusterId)
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "Elasticsearch \"" + b.ElasticsearchCluster.Name + "\""))
            .ToListAsync(ct));
        uses.AddRange(await db.IdentityBindings
            .Where(b => components.Contains(b.KeycloakRealm.ComponentConfig.ClusterComponentId))
            .Select(b => new ServiceUse(b.Id, b.AppDeploymentId, "Keycloak realm \"" + b.KeycloakRealm.RealmName + "\""))
            .ToListAsync(ct));

        // A binding of a deployment that goes with the cluster anyway is not news; the rest are.
        uses = [.. uses.Where(u => !deploymentsGoingAnyway.Contains(u.DeploymentId))];

        // The allowances to use a database or cache here.
        List<ServiceAllowance> allowances = [];
        allowances.AddRange(await db.AppAllowedDatabases
            .Where(a => a.CnpgDatabase!.CnpgCluster.KubernetesClusterId == clusterId)
            .Select(a => new ServiceAllowance(a.Id, a.AppId, a.EnvironmentId, a.App.Customer.TenantId, a.App.Name, a.Environment.Name,
                "PostgreSQL database \"" + a.CnpgDatabase!.Name + "\""))
            .ToListAsync(ct));
        allowances.AddRange(await db.AppAllowedDatabases
            .Where(a => a.RegisteredPostgresDatabase!.RegisteredPostgresInstance.KubernetesClusterId == clusterId)
            .Select(a => new ServiceAllowance(a.Id, a.AppId, a.EnvironmentId, a.App.Customer.TenantId, a.App.Name, a.Environment.Name,
                "PostgreSQL database \"" + a.RegisteredPostgresDatabase!.Name + "\""))
            .ToListAsync(ct));
        allowances.AddRange(await db.AppAllowedDatabases
            .Where(a => a.MongoDatabase!.MongoCluster.KubernetesClusterId == clusterId)
            .Select(a => new ServiceAllowance(a.Id, a.AppId, a.EnvironmentId, a.App.Customer.TenantId, a.App.Name, a.Environment.Name,
                "MongoDB database \"" + a.MongoDatabase!.Name + "\""))
            .ToListAsync(ct));
        allowances.AddRange(await db.AppAllowedCaches
            .Where(a => a.RedisCluster.KubernetesClusterId == clusterId)
            .Select(a => new ServiceAllowance(a.Id, a.AppId, a.EnvironmentId, a.App.Customer.TenantId, a.App.Name, a.Environment.Name,
                "Redis \"" + a.RedisCluster.Name + "\""))
            .ToListAsync(ct));

        // The realms and registry projects here that are linked to an app.
        List<AppLinkHere> appLinks = [];
        appLinks.AddRange(await db.KeycloakRealms
            .Where(r => r.LinkedAppId != null && components.Contains(r.ComponentConfig.ClusterComponentId))
            .Select(r => new AppLinkHere(r.Id, r.LinkedApp!.Customer.TenantId, r.LinkedApp.Name, "Keycloak realm \"" + r.RealmName + "\""))
            .ToListAsync(ct));
        appLinks.AddRange(await db.HarborProjects
            .Where(p => p.LinkedAppId != null && components.Contains((Guid?)p.HarborComponentConfig.ClusterComponentId))
            .Select(p => new AppLinkHere(p.Id, p.LinkedApp!.Customer.TenantId, p.LinkedApp.Name, "Harbor project \"" + p.ProjectName + "\""))
            .ToListAsync(ct));

        // Where the bound deployments run — read once.
        List<Guid> usedBy = [.. uses.Select(u => u.DeploymentId).Distinct()];
        List<DeploymentPlace> places = await db.AppDeployments
            .Where(d => usedBy.Contains(d.Id))
            .Select(d => new DeploymentPlace(d.Id, d.AppId, d.EnvironmentId, d.App.Customer.TenantId, d.App.Name, d.Environment.Name, d.Name, d.Cluster.Name))
            .ToListAsync(ct);
        Dictionary<Guid, DeploymentPlace> placeOf = places.ToDictionary(p => p.Id);

        List<ServiceLinkFromElsewhere> links = [];
        int othersLinks = 0;

        foreach (ServiceUse use in uses)
        {
            DeploymentPlace place = placeOf[use.DeploymentId];

            if (place.OwnerTenantId != tenantId)
            {
                othersLinks++;
                continue;
            }

            links.Add(new ServiceLinkFromElsewhere(use.LinkId, place.AppName, place.EnvironmentName, place.Name, place.ClusterName, use.Service));
        }

        // An allowance is the app's, and the app stays even when every deployment of it here goes:
        // it loses the permission all the same, so it is always listed.
        foreach (ServiceAllowance allowance in allowances)
        {
            if (allowance.OwnerTenantId != tenantId)
            {
                othersLinks++;
                continue;
            }

            links.Add(new ServiceLinkFromElsewhere(allowance.LinkId, allowance.AppName, allowance.EnvironmentName, null, null, allowance.Service));
        }

        // A realm or registry project linked to an app is the app's too, in every environment.
        foreach (AppLinkHere appLink in appLinks)
        {
            if (appLink.OwnerTenantId != tenantId)
            {
                othersLinks++;
                continue;
            }

            links.Add(new ServiceLinkFromElsewhere(appLink.LinkId, appLink.AppName, "all environments", null, null, appLink.Service)
            {
                AppWideLink = "linked to it",
            });
        }

        List<ServiceLinkFromElsewhere> ordered = [.. links
            .OrderBy(l => l.AppName).ThenBy(l => l.EnvironmentName).ThenBy(l => l.DeploymentName).ThenBy(l => l.Service)];

        return (ordered, othersLinks);
    }

    /// <summary>
    /// Clears what would trip a cluster's own cascade, for a single unregister and for a tenant
    /// purge alike.
    ///
    /// <para>Deleting a cluster cascades through its components and the services on them, and a
    /// few rows are reached by two of those paths at once, one of them Restrict: an Elasticsearch
    /// binding (via its ES cluster, and via the ES user it holds by Restrict), a remote link
    /// between two ES clusters, a mail account (via its config, and via its domain), a directory
    /// group member (via its group, and via its user). Which path the database follows first is
    /// its own choice, and Postgres's choice can be the one that refuses — so they go first,
    /// leaf-first. These are EntKube's rows only; nothing on the mail server, directory or
    /// Elasticsearch is touched.</para>
    ///
    /// <para>The components come from Catalog's contract rather than a query on its table, because
    /// Catalog owns them (see <c>CatalogContractAdoptionTests</c>).</para>
    ///
    /// <para>A storage link provisioned from one of the cluster's components belongs to its
    /// environment and lives on; only its "provisioned from" pointer is cleared. It is NOT
    /// deleted, because vaulted secrets point at it.</para>
    ///
    /// <para>And the settings filed against the cluster go with it, whichever tenant wrote them
    /// (see <see cref="FindClusterSettingsAsync"/> for each kind and why); a RUM site only loses
    /// its link, a vault secret that synced to the cluster stops syncing, and a blueprint
    /// rollout's step still waiting for the cluster is skipped.</para>
    /// </summary>
    private static async Task ClearClusterReferencesAsync(
        ApplicationDbContext db, IQueryable<Guid> clusterIds, IReadOnlyCollection<Guid> clusterComponentIds, CancellationToken ct)
    {
        IQueryable<Guid> searchClusterIds = db.ElasticsearchClusters
            .Where(e => clusterIds.Contains(e.KubernetesClusterId))
            .Select(e => e.Id);
        List<Guid?> componentIds = clusterComponentIds.Select(c => (Guid?)c).ToList();

        await db.ElasticsearchBindings
            .Where(b => searchClusterIds.Contains(b.ElasticsearchClusterId) || searchClusterIds.Contains(b.ElasticsearchUser.ElasticsearchClusterId))
            .ExecuteDeleteAsync(ct);
        await db.ElasticsearchRemoteLinks
            .Where(l => searchClusterIds.Contains(l.LocalClusterId) || searchClusterIds.Contains(l.RemoteClusterId))
            .ExecuteDeleteAsync(ct);
        await db.StalwartMailAccounts
            .Where(a => componentIds.Contains(a.Config.ClusterComponentId))
            .ExecuteDeleteAsync(ct);
        await db.OpenLdapGroupMembers
            .Where(m => componentIds.Contains(m.Group.Config.ClusterComponentId) || componentIds.Contains(m.User.Config.ClusterComponentId))
            .ExecuteDeleteAsync(ct);
        await db.StorageLinks
            .Where(l => componentIds.Contains(l.ComponentId))
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.ComponentId, (Guid?)null), ct);

        // Maintenance windows and alert routing rules scoped to the cluster. The database would
        // set their cluster to null, and to everything that reads them no cluster means every
        // cluster: a window for this one would silence incidents on all of them, a rule matching
        // it would match everything. They go with the cluster instead — whichever tenant wrote them.
        await db.MaintenanceWindows
            .Where(w => w.ClusterId != null && clusterIds.Contains(w.ClusterId.Value))
            .ExecuteDeleteAsync(ct);
        await db.AlertRoutingRules
            .Where(r => r.MatchClusterId != null && clusterIds.Contains(r.MatchClusterId.Value))
            .ExecuteDeleteAsync(ct);

        // The monitoring filed against the cluster by its id alone — no key, so the database
        // would leave it pointing at nothing. A synthetic check would go on probing and file its
        // alert on a cluster that is gone, which the database refuses, so the alert would never
        // fire again; a telemetry alert rule with no cluster evaluates every cluster. The rules
        // go first, together with any rule a departing check or objective keeps for itself, then
        // the objectives (and any built on a departing check), then the checks. Their history —
        // check results, daily tallies — goes with them by cascade.
        IQueryable<Guid> checkIds = db.SyntheticChecks
            .Where(c => clusterIds.Contains(c.ClusterId))
            .Select(c => c.Id);
        IQueryable<Guid> objectiveIds = db.ServiceLevelObjectives
            .Where(s => clusterIds.Contains(s.ClusterId) || (s.CheckId != null && checkIds.Contains(s.CheckId.Value)))
            .Select(s => s.Id);

        await db.TelemetryAlertRules
            .Where(r => (r.ClusterId != null && clusterIds.Contains(r.ClusterId.Value))
                        || (r.CheckId != null && checkIds.Contains(r.CheckId.Value))
                        || (r.SloId != null && objectiveIds.Contains(r.SloId.Value)))
            .ExecuteDeleteAsync(ct);
        await db.ServiceLevelObjectives
            .Where(s => clusterIds.Contains(s.ClusterId) || (s.CheckId != null && checkIds.Contains(s.CheckId.Value)))
            .ExecuteDeleteAsync(ct);
        await db.SyntheticChecks
            .Where(c => clusterIds.Contains(c.ClusterId))
            .ExecuteDeleteAsync(ct);

        // A RUM site is the customer's front end, not the cluster's. It stays, and only loses its
        // link: to its readers no cluster means "nothing to cross-link traces to", which narrows
        // what it shows rather than widening it.
        await db.RumSites
            .Where(s => s.ClusterId != null && clusterIds.Contains(s.ClusterId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.ClusterId, (Guid?)null), ct);

        // The cluster's mesh mTLS postures, trust bundles (their source certificates go with them
        // by cascade) and certificate distributions pinned to it. These are EntKube's records of
        // what it applied there; what is on the cluster itself is left as it is.
        await db.MeshMtlsPolicies
            .Where(p => clusterIds.Contains(p.ClusterId))
            .ExecuteDeleteAsync(ct);
        await db.CaTrustBundles
            .Where(b => clusterIds.Contains(b.ClusterId))
            .ExecuteDeleteAsync(ct);
        await db.CertificateDistributions
            .Where(d => d.ClusterId != null && clusterIds.Contains(d.ClusterId.Value))
            .ExecuteDeleteAsync(ct);

        // The blueprint rollouts still to reach the cluster. A target names its cluster by id
        // alone; left pending, it would fail to start once its turn came, and a failed start
        // fails the whole rollout. So its step for this cluster is skipped — as cancelling a
        // rollout skips what it had not reached — and a target that already ran stays as it was,
        // as history.
        DateTime now = DateTime.UtcNow;
        List<Guid> rolloutIds = await db.BlueprintRolloutTargets
            .Where(t => clusterIds.Contains(t.ClusterId) && t.Status == RolloutTargetStatus.Pending)
            .Select(t => t.RolloutId)
            .Distinct()
            .ToListAsync(ct);

        await db.BlueprintRolloutTargets
            .Where(t => clusterIds.Contains(t.ClusterId) && t.Status == RolloutTargetStatus.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(t => t.Status, RolloutTargetStatus.Skipped)
                .SetProperty(t => t.FinishedAt, (DateTime?)now), ct);

        // A rollout whose skipped target was the last one left would never be promoted again,
        // and an unfinished rollout refuses every new one of its blueprint. With nothing pending
        // and nothing running, it is finished: completed, its skipped target saying why.
        await db.BlueprintRollouts
            .Where(r => rolloutIds.Contains(r.Id)
                        && r.Status == RolloutStatus.InProgress
                        && !r.Targets.Any(t => t.Status == RolloutTargetStatus.Pending || t.Status == RolloutTargetStatus.Running))
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, RolloutStatus.Completed)
                .SetProperty(r => r.FinishedAt, (DateTime?)now), ct);

        // The vault secrets that sync to the cluster as a Kubernetes Secret. The database would
        // clear their cluster and leave them syncing, and to the deployment importer a syncing
        // secret with no cluster is one synced to every cluster — it would take a live Secret of
        // the same name on any other cluster for EntKube's own and not import it. So their sync
        // is turned off, explicitly. The secret, its value, and the Secret name and namespace it
        // synced as are kept: syncing it somewhere else is a matter of choosing the cluster.
        await db.VaultSecrets
            .Where(s => s.KubernetesClusterId != null && clusterIds.Contains(s.KubernetesClusterId.Value))
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.SyncToKubernetes, false)
                .SetProperty(s => s.KubernetesClusterId, (Guid?)null), ct);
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

/// <summary>
/// A deployment record that unregistering a cluster would remove: named the way the person knows
/// it — app, environment, deployment. <paramref name="OnOtherCluster"/> names the cluster it
/// actually targets when that is not the one being unregistered: an app-of-apps child that goes
/// only because its parent does.
/// </summary>
public sealed record DeploymentOnCluster(
    Guid Id, string AppName, string EnvironmentName, string DeploymentName, string? OnOtherCluster);

/// <summary>
/// What unregistering a cluster would mean: the deployment records it takes along, the links of
/// apps on other clusters to a service on it that go too, and what refuses it.
/// </summary>
public sealed record ClusterUnregisterPlan(
    IReadOnlyList<DeploymentOnCluster> Deployments,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<ServiceLinkFromElsewhere> LinksFromElsewhere)
{
    public static ClusterUnregisterPlan Empty { get; } = new([], [], []);

    /// <summary>
    /// Everything the person has to confirm by name: each deployment record and each link. This is
    /// what the page passes back as its confirmation, so nothing listed later goes unconfirmed.
    /// </summary>
    public IEnumerable<Guid> RemovalIds => Deployments.Select(d => d.Id).Concat(LinksFromElsewhere.Select(l => l.Id));

    /// <summary>
    /// This tenant's settings filed against the cluster that go with it, in words: maintenance
    /// windows, alert routing rules, synthetic checks, objectives, telemetry alert rules, mesh
    /// mTLS postures, trust bundles, certificate distributions — and RUM sites, which stay but
    /// lose their link, and blueprint rollouts whose step for the cluster is skipped. Not
    /// confirmed one by one: they are the cluster's own, and left behind they would point at
    /// nothing, or apply to every cluster.
    /// </summary>
    public IReadOnlyList<string> ClusterSettings { get; init; } = [];

    /// <summary>
    /// How many such settings another tenant filed against this cluster, apart from RUM sites.
    /// They go too; their names are that tenant's business, so they are only counted.
    /// </summary>
    public int OtherTenantsClusterSettings { get; init; }

    /// <summary>How many of this tenant's vault secrets sync to the cluster, and stop syncing when it goes.</summary>
    public int VaultSecretsThatStopSyncing { get; init; }

    /// <summary>How many of another tenant's RUM sites are linked to the cluster; they stay, and lose the link.</summary>
    public int OtherTenantsRumSitesUnlinked { get; init; }

    /// <summary>How many of another tenant's vault secrets sync to the cluster, and stop syncing when it goes.</summary>
    public int OtherTenantsVaultSecretsThatStopSyncing { get; init; }

    /// <summary>
    /// What happens to another tenant's settings, in words, or empty when there are none: "2 of
    /// another tenant removed; 1 of their RUM sites stays, unlinked". The dialog and the audit
    /// text both say it this way.
    /// </summary>
    public string OtherTenantsInWords
    {
        get
        {
            int removed = OtherTenantsClusterSettings;
            int unlinked = OtherTenantsRumSitesUnlinked;
            string stays = unlinked == 1 ? "stays" : "stay";

            if (removed > 0 && unlinked > 0)
            {
                return $"{removed} of another tenant removed; {unlinked} of their RUM sites {stays}, unlinked";
            }

            if (removed > 0)
            {
                return $"{removed} of another tenant removed";
            }

            if (unlinked > 0)
            {
                return $"{unlinked} RUM {(unlinked == 1 ? "site" : "sites")} of another tenant {stays}, unlinked";
            }

            return "";
        }
    }
}

/// <summary>
/// An app on another cluster that loses its link to a service on the cluster being unregistered:
/// the app, the environment, the deployment and where it runs, and the service in words.
/// <paramref name="DeploymentName"/> and <paramref name="DeploymentCluster"/> are null for an
/// app's allowance to use the service, which belongs to the app rather than one deployment.
/// </summary>
public sealed record ServiceLinkFromElsewhere(
    Guid Id, string AppName, string EnvironmentName, string? DeploymentName, string? DeploymentCluster, string Service)
{
    /// <summary>
    /// How the app is tied to the service when no deployment is: "allowed to use it" for an
    /// allowance, "linked to it" for a Keycloak realm or Harbor project linked to the app.
    /// </summary>
    public string AppWideLink { get; init; } = "allowed to use it";
}

/// <summary>How an unregister ended.</summary>
public enum ClusterUnregisterOutcome
{
    /// <summary>EntKube has forgotten the cluster. The cluster itself was not touched.</summary>
    Unregistered,

    /// <summary>Not this tenant's cluster, or already gone.</summary>
    NotFound,

    /// <summary>Deployment records still target it and their removal was not confirmed. Nothing was deleted.</summary>
    DeploymentsTargetIt,

    /// <summary>Something has to be removed first (see the plan's blockers). Nothing was deleted.</summary>
    Blocked,

    /// <summary>The database refused. The transaction rolled back; nothing was deleted.</summary>
    Failed,

    /// <summary>
    /// Apps on other clusters use a service on it, and the removal of those links was not
    /// confirmed. Nothing was deleted.
    /// </summary>
    LinksFromElsewhere,
}

/// <summary>
/// The answer to an unregister, in words the page can show as they are, and with the plan it was
/// decided on so the page can list what stands in the way.
/// </summary>
public sealed record ClusterUnregisterResult(ClusterUnregisterOutcome Outcome, string Message, ClusterUnregisterPlan Plan)
{
    public bool Succeeded => Outcome == ClusterUnregisterOutcome.Unregistered;

    public static ClusterUnregisterResult Unregistered(ClusterUnregisterPlan plan) =>
        new(ClusterUnregisterOutcome.Unregistered, "The cluster was unregistered. It and everything running on it were left untouched.", plan);

    public static ClusterUnregisterResult NotFound() =>
        new(ClusterUnregisterOutcome.NotFound, "This cluster is not registered in this tenant any more.", ClusterUnregisterPlan.Empty);

    public static ClusterUnregisterResult DeploymentsTargetIt(ClusterUnregisterPlan plan) =>
        new(ClusterUnregisterOutcome.DeploymentsTargetIt,
            $"{DeploymentRecords(plan.Deployments.Count)} {(plan.Deployments.Count == 1 ? "still targets" : "still target")} this cluster. " +
            "Unregistering it removes those records too, " +
            "so it needs you to confirm that — or move the deployments first. Nothing was changed.",
            plan);

    public static ClusterUnregisterResult LinksFromElsewhere(ClusterUnregisterPlan plan) =>
        new(ClusterUnregisterOutcome.LinksFromElsewhere,
            $"{Links(plan.LinksFromElsewhere.Count)} from apps on other clusters {(plan.LinksFromElsewhere.Count == 1 ? "uses" : "use")} a service on this cluster. " +
            "Unregistering it removes those links too, so it needs you to confirm that. Nothing was changed.",
            plan);

    public static ClusterUnregisterResult Blocked(ClusterUnregisterPlan plan) =>
        new(ClusterUnregisterOutcome.Blocked, string.Join(" ", plan.Blockers), plan);

    public static ClusterUnregisterResult Failed(ClusterUnregisterPlan plan, string reason) =>
        new(ClusterUnregisterOutcome.Failed, $"Unregistering the cluster failed and nothing was changed: {reason}", plan);

    /// <summary>
    /// The cluster's components changed between Catalog's first answer and the plan — a
    /// component installed or removed a moment ago. Nothing was deleted; looking again is all it takes.
    /// </summary>
    public static ClusterUnregisterResult ComponentsChanged(ClusterUnregisterPlan plan) =>
        new(ClusterUnregisterOutcome.Failed,
            "The cluster's components changed while it was being unregistered, so nothing was changed. Please try again.",
            plan);

    /// <summary>
    /// The database refused part of the unregister, and the transaction rolled back. Usually a
    /// reference nobody mapped: the person is shown what the database said. But a serializable
    /// transaction is also aborted when somebody changed what it read at the same moment — that
    /// is timing, not a fault, and the answer is simply to try again.
    /// </summary>
    public static ClusterUnregisterResult FromDatabaseRefusal(ClusterUnregisterPlan plan, Exception ex)
    {
        if (IsConcurrencyConflict(ex))
        {
            return new(ClusterUnregisterOutcome.Failed,
                "Somebody changed this cluster's records while it was being unregistered, so nothing was changed. Please try again.",
                plan);
        }

        // EF wraps what the database said when the refusal came through SaveChanges.
        Exception said = ex.InnerException ?? ex;
        return Failed(plan, said.Message);
    }

    /// <summary>
    /// Whether a database error is a concurrency conflict — another transaction got there first —
    /// rather than a fault. Each provider says it its own way, so each is asked in its own words,
    /// anywhere in the chain of exceptions (EF wraps what the database said):
    /// <list type="bullet">
    /// <item>PostgreSQL reports a SQLSTATE: 40001 for a serialization failure, 40P01 for a deadlock.</item>
    /// <item>SQL Server — the default provider — reports no SQLSTATE but an error number: 1205 when
    /// its transaction was chosen as the deadlock victim, 3960 for a snapshot update conflict. Its
    /// exception is recognised by its type's name, so this needs no reference to its client library.</item>
    /// <item>SQLite reports BUSY (5) or LOCKED (6) when another connection holds the database.</item>
    /// </list>
    /// </summary>
    public static bool IsConcurrencyConflict(Exception ex)
    {
        for (Exception? said = ex; said is not null; said = said.InnerException)
        {
            if (said is System.Data.Common.DbException { SqlState: "40001" or "40P01" })
            {
                return true;
            }

            if (said is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }

            // SQL Server's exception, by name: its error number is a public property.
            if (said.GetType().Name == "SqlException"
                && said.GetType().GetProperty("Number")?.GetValue(said) is int number
                && number is 1205 or 3960)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>"1 deployment record", "3 deployment records".</summary>
    public static string DeploymentRecords(int count) =>
        count == 1 ? "1 deployment record" : $"{count} deployment records";

    /// <summary>"1 link", "3 links".</summary>
    public static string Links(int count) =>
        count == 1 ? "1 link" : $"{count} links";
}
