using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// Removing a tenant failed on a running installation with
/// <c>23503: update or delete on table "Apps" violates foreign key constraint
/// "FK_Tickets_Apps_AppId" on table "Tickets"</c>.
///
/// <para>The purge deletes a tenant's apps before its customers, and it is the customers that
/// take the tickets with them. A ticket that names an app therefore still pointed at it when the
/// apps went, and the database refused. A mapping pass over the model found the same shape in a
/// dozen more places: support records that name an app (time entries, work authorisations,
/// contract contacts, ticket-bridge defaults), just-in-time grants nothing ever deleted, mail and
/// on-call shifts that point at rows a later step removes, a storage link left pointing at a
/// cluster component, and "diamonds" — a row reached by two cascade paths, one of which is
/// Restrict, so the outcome depends on which path the database happens to follow first.</para>
///
/// <para>These tests seed one of each and remove the tenant on a database that enforces its
/// foreign keys, the way Postgres does. A ticket of <b>another</b> tenant that names this
/// tenant's app is kept: its app link is optional, so it is cleared rather than the ticket
/// deleted.</para>
/// </summary>
public class TenantPurgeReferenceGapsTests : IDisposable
{
    private readonly InterceptingTestDb db;
    private readonly TenantService tenants;

    public TenantPurgeReferenceGapsTests()
    {
        db = new InterceptingTestDb(new byte[32]);
        tenants = new TenantService(db.Factory, db.CreateVaultService(), new EntKube.Web.Modules.Api.CatalogApi(db.Factory));
    }

    public void Dispose()
    {
        db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The reported bug, alone: one ticket naming one app.</summary>
    [Fact]
    public async Task DeleteTenant_WhenATicketNamesOneOfItsApps_RemovesTheTenantAndTheTicket()
    {
        // A tenant with a customer, an app, and a support ticket filed against that app.
        Guid tenantId = Guid.NewGuid();
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();
        Guid ticketId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
            ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Cust" });
            ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "billing" });
            ctx.Tickets.Add(new Ticket
            {
                Id = ticketId, TenantId = tenantId, CustomerId = customerId, AppId = appId,
                Number = 1, Title = "Billing is down",
            });
            await ctx.SaveChangesAsync();
        }

        // Removing the tenant succeeds, and the ticket goes with its customer.
        bool removed = await tenants.DeleteTenantAsync(tenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Tenants.AnyAsync(t => t.Id == tenantId)).Should().BeFalse();
        (await check.Tickets.AnyAsync(t => t.Id == ticketId)).Should().BeFalse();
    }

    /// <summary>
    /// One of everything the mapping pass listed, in the tenant being removed — and a second
    /// tenant whose ticket names the first tenant's app, which must survive with the link cleared.
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WithOneOfEveryReferenceTheMapFound_RemovesItAndLeavesTheOtherTenantsTicket()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);

        // The other tenant has a ticket that names OUR app. Ticket.AppId is optional, so the
        // safe behaviour is to keep their ticket and clear the link, not to delete it.
        Guid foreignTicketId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.Tickets.Add(new Ticket
            {
                Id = foreignTicketId, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId,
                AppId = ours.AppId, Number = 3, Title = "Their ticket about our app",
            });
            await ctx.SaveChangesAsync();
        }

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();

        // Our tenant is gone, and so is everything that hung off it.
        (await check.Tenants.AnyAsync(t => t.Id == ours.TenantId)).Should().BeFalse();
        (await check.Tickets.CountAsync(t => t.TenantId == ours.TenantId)).Should().Be(0);
        (await check.JitGrants.CountAsync(g => g.TenantId == ours.TenantId)).Should().Be(0);
        (await check.TimeEntries.CountAsync(t => t.TenantId == ours.TenantId)).Should().Be(0);
        (await check.WorkAuthorisations.CountAsync(w => w.TenantId == ours.TenantId)).Should().Be(0);
        (await check.ContractContacts.CountAsync(c => c.TenantId == ours.TenantId)).Should().Be(0);
        (await check.TicketBridgeConnections.CountAsync(c => c.TenantId == ours.TenantId)).Should().Be(0);
        (await check.ExternalTicketLinks.CountAsync(l => l.TenantId == ours.TenantId)).Should().Be(0);
        (await check.InboundMailMessages.CountAsync(m => m.TenantId == ours.TenantId)).Should().Be(0);
        (await check.OnCallSchedules.CountAsync(s => s.TenantId == ours.TenantId)).Should().Be(0);
        (await check.Subconsultants.CountAsync(s => s.TenantId == ours.TenantId)).Should().Be(0);
        (await check.StorageLinks.CountAsync(l => l.TenantId == ours.TenantId)).Should().Be(0);
        (await check.ElasticsearchClusters.CountAsync(e => e.TenantId == ours.TenantId)).Should().Be(0);
        (await check.StalwartComponentConfigs.CountAsync(s => s.TenantId == ours.TenantId)).Should().Be(0);
        (await check.OpenLdapComponentConfigs.CountAsync(o => o.TenantId == ours.TenantId)).Should().Be(0);
        (await check.ExternalGroupMappings.CountAsync(m => m.TenantId == ours.TenantId)).Should().Be(0);
        (await check.GitKnownHosts.CountAsync(h => h.TenantId == ours.TenantId)).Should().Be(0);
        (await check.ApplicationContracts.CountAsync(c => c.TenantId == ours.TenantId)).Should().Be(0);
        (await check.KubernetesClusters.CountAsync(c => c.TenantId == ours.TenantId)).Should().Be(0);

        // The other tenant is whole: its own copy of everything is still there.
        (await check.Tenants.AnyAsync(t => t.Id == theirs.TenantId)).Should().BeTrue();
        (await check.Apps.AnyAsync(a => a.Id == theirs.AppId)).Should().BeTrue();
        (await check.Tickets.AnyAsync(t => t.Id == theirs.TicketId)).Should().BeTrue();
        (await check.JitGrants.CountAsync(g => g.TenantId == theirs.TenantId)).Should().Be(1);
        (await check.StorageLinks.CountAsync(l => l.TenantId == theirs.TenantId)).Should().Be(1);
        (await check.KubernetesClusters.CountAsync(c => c.TenantId == theirs.TenantId)).Should().Be(1);

        // And their ticket about our app survives, with the link to the vanished app cleared.
        Ticket foreign = await check.Tickets.AsNoTracking().SingleAsync(t => t.Id == foreignTicketId);
        foreign.AppId.Should().BeNull("the app it named was removed with its tenant, but the ticket is theirs");
    }

    /// <summary>
    /// A work authorisation says what the customer approved. With neither a ticket nor an app it
    /// is the customer's go-ahead for the whole month — and with no hours, without a ceiling.
    /// So when the ticket or app an authorisation was given for goes with the purged tenant, the
    /// authorisation goes too. Clearing its links instead would quietly turn another tenant's
    /// narrow "yes, for this ticket" into a blanket "yes, for everything this month".
    ///
    /// <para>How a tenant comes to hold an authorisation for this tenant's ticket: the ticket was
    /// filed with them and moved here. A move rewrites the ticket's own tenant and customer, and
    /// nothing else.</para>
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenAnotherTenantAuthorisedWorkOnOneOfItsTicketsOrApps_DeletesThatAuthorisationRatherThanWideningIt()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        Guid forOurTicket = Guid.NewGuid();
        Guid forOurApp = Guid.NewGuid();
        Guid theirBlanket = Guid.NewGuid();
        DateTime month = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            // Their customer approved, without a ceiling, work on a ticket that has since moved to
            // us, and work on one of our apps; and separately gave a blanket go-ahead of 10 hours.
            ctx.WorkAuthorisations.AddRange(
                new WorkAuthorisation
                {
                    Id = forOurTicket, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId,
                    TicketId = ours.TicketId, Month = month, ApprovedBy = "their customer",
                },
                new WorkAuthorisation
                {
                    Id = forOurApp, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId,
                    AppId = ours.AppId, Month = month, ApprovedBy = "their customer",
                },
                new WorkAuthorisation
                {
                    Id = theirBlanket, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId,
                    Month = month, Hours = 10m, ApprovedBy = "their customer",
                });
            await ctx.SaveChangesAsync();
        }

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();

        // The two narrow approvals went with what they were given for.
        (await check.WorkAuthorisations.AnyAsync(w => w.Id == forOurTicket)).Should().BeFalse();
        (await check.WorkAuthorisations.AnyAsync(w => w.Id == forOurApp)).Should().BeFalse();

        // Their blanket approval is exactly as it was, and it is still the only blanket one.
        List<WorkAuthorisation> blanket = await check.WorkAuthorisations.AsNoTracking()
            .Where(w => w.TenantId == theirs.TenantId && w.TicketId == null && w.AppId == null)
            .ToListAsync();
        blanket.Should().ContainSingle();
        blanket[0].Id.Should().Be(theirBlanket);
        blanket[0].Hours.Should().Be(10m);
    }

    /// <summary>
    /// A ticket moved from one tenant to another keeps what is written on it — attachments, issue
    /// links, highlights, drafts, notifications, who is looking at it. The move rewrites each of
    /// those rows to the tenant the ticket now lives in, so purging the tenant it LEFT does not
    /// strip a ticket that is no longer its own, and the destination can still read them the way
    /// its ticket screen does. A row with no ticket at all (a draft of a new ticket) still goes
    /// with its tenant.
    ///
    /// <para>What the destination can NOT reach after the purge is the attachment's bytes: they
    /// stay in the bucket of the tenant the ticket left, behind a storage link that the purge
    /// deletes. The row says the file existed, its name and size; opening it finds nothing.</para>
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenOneOfItsTicketsMovedToAnotherTenant_LeavesThatTicketWhatIsWrittenOnIt()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        WrittenOnATicket written = await SeedATicketWithWhatIsWrittenOnItAsync(ours);

        // The ticket moves to them the way an agent moves it: through the ticket service.
        using Microsoft.Data.Sqlite.SqliteConnection support = new(db.ConnectionString);
        support.Open();
        TestDbContextFactory supportFactory = new(support);
        EntKube.Web.Services.Tickets.TicketService tickets = new(
            supportFactory, new EntKube.Web.Services.Contracts.ContractService(supportFactory), SilentTicketNotifier.For(supportFactory));

        await tickets.MoveAsync(ours.TenantId, written.TicketId, theirs.CustomerId, theirs.AppId, "agent", "It is theirs.", DateTime.UtcNow);

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await AssertTheTicketKeptWhatIsWrittenOnItAsync(written, ours, theirs, supportFactory);
    }

    /// <summary>
    /// A ticket moved before the move took its rows along still has them in the tenant it left:
    /// every attachment, issue link, highlight, draft, notification and presence on it carries
    /// the SOURCE tenant. Databases written before that fix hold such rows, and nothing rewrote
    /// them. So the purge deletes what is written on a ticket by the ticket, not by the tenant
    /// column: the moved ticket is not ours any more, and keeps all of it. The destination sees
    /// the file too, because a ticket's files are admitted by whose ticket it is.
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenATicketMovedAwayBeforeMovesTookItsRowsAlong_StillLeavesThatTicketWhatIsWrittenOnIt()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        WrittenOnATicket written = await SeedATicketWithWhatIsWrittenOnItAsync(ours);

        // The move as it used to be: the ticket's own tenant and customer were rewritten, and
        // nothing else — every row written on it still says OUR tenant.
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            await ctx.Tickets.Where(t => t.Id == written.TicketId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.TenantId, theirs.TenantId).SetProperty(t => t.CustomerId, theirs.CustomerId));
            (await ctx.TicketAttachments.SingleAsync(a => a.Id == written.AttachmentId)).TenantId.Should().Be(ours.TenantId);
        }

        using Microsoft.Data.Sqlite.SqliteConnection support = new(db.ConnectionString);
        support.Open();
        TestDbContextFactory supportFactory = new(support);

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await AssertTheTicketKeptWhatIsWrittenOnItAsync(written, ours, theirs, supportFactory);
    }

    private sealed record WrittenOnATicket(
        Guid TicketId, Guid AttachmentId, Guid IssueLinkId, Guid HighlightId, Guid NoteDraftId, Guid NotificationId, Guid NewTicketDraftId);

    /// <summary>
    /// A ticket filed with a tenant that turns out to be another's, and what that tenant's agents
    /// wrote on it before anybody noticed — each row carrying their tenant. And a draft of a new
    /// ticket, which belongs to no ticket at all.
    /// </summary>
    private async Task<WrittenOnATicket> SeedATicketWithWhatIsWrittenOnItAsync(Seeded ours)
    {
        WrittenOnATicket written = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using ApplicationDbContext ctx = db.CreateContext();
        ctx.Tickets.Add(new Ticket
        {
            Id = written.TicketId, TenantId = ours.TenantId, CustomerId = ours.CustomerId, Number = 7, Title = "Their app is down",
        });
        await ctx.SaveChangesAsync();

        TicketEvent comment = new() { Id = Guid.NewGuid(), TicketId = written.TicketId, Kind = TicketEventKind.Note, Detail = "Logs attached." };
        ctx.TicketEvents.Add(comment);
        await ctx.SaveChangesAsync();

        ctx.TicketAttachments.Add(new TicketAttachment
        {
            Id = written.AttachmentId, TenantId = ours.TenantId, TicketId = written.TicketId, FileName = "error.log",
            Size = 42, Stored = true, ObjectKey = $"{ours.TenantId:N}/error", StorageLinkId = ours.StorageLinkId,
        });
        ctx.TicketIssueLinks.Add(new TicketIssueLink
        {
            Id = written.IssueLinkId, TenantId = ours.TenantId, TicketId = written.TicketId,
            Url = "https://issues.example.invalid/1", Reference = "BUG-1",
        });
        ctx.TicketHighlights.Add(new TicketHighlight
        {
            Id = written.HighlightId, TenantId = ours.TenantId, EventId = comment.Id, Text = "Logs attached.",
        });
        ctx.TicketDrafts.Add(new TicketDraft { Id = written.NoteDraftId, TenantId = ours.TenantId, TicketId = written.TicketId, Kind = TicketDraftKind.SharedNote, Text = "Call them back." });
        ctx.TicketPresences.Add(new TicketPresence { TicketId = written.TicketId, TenantId = ours.TenantId, UserId = "agent-1", Name = "Agent" });
        ctx.UserNotifications.Add(new UserNotification { Id = written.NotificationId, TenantId = ours.TenantId, UserId = "agent-1", TicketId = written.TicketId, Text = "New ticket" });
        ctx.TicketDrafts.Add(new TicketDraft { Id = written.NewTicketDraftId, TenantId = ours.TenantId, Kind = TicketDraftKind.SharedNewTicket, Title = "Half-written" });
        await ctx.SaveChangesAsync();
        return written;
    }

    /// <summary>
    /// After our tenant was purged, the ticket that now lives in theirs still has everything
    /// written on it, they can still list its file the way their ticket screen does, and our
    /// draft of a new ticket went with us.
    /// </summary>
    private async Task AssertTheTicketKeptWhatIsWrittenOnItAsync(WrittenOnATicket written, Seeded ours, Seeded theirs, TestDbContextFactory supportFactory)
    {
        await using ApplicationDbContext check = db.CreateContext();

        (await check.TicketIssueLinks.AnyAsync(l => l.Id == written.IssueLinkId)).Should().BeTrue();
        (await check.TicketHighlights.AnyAsync(h => h.Id == written.HighlightId)).Should().BeTrue();
        (await check.TicketDrafts.AnyAsync(d => d.Id == written.NoteDraftId)).Should().BeTrue();
        (await check.TicketPresences.AnyAsync(p => p.TicketId == written.TicketId)).Should().BeTrue();
        (await check.UserNotifications.AnyAsync(n => n.Id == written.NotificationId)).Should().BeTrue();

        // They can still read the attachment the way their ticket screen does: its name, its
        // size, that it was kept. The bytes were in our bucket, behind the storage link the purge
        // just deleted, so the row still points at that link — the object store resolves a link
        // only through the asking tenant, and theirs has no such link.
        EntKube.Web.Services.Tickets.TicketAttachmentService attachments = new(supportFactory, new UnconfiguredAttachmentStore());
        List<EntKube.Web.Services.Tickets.AttachmentView> theirView = await attachments.ForTicketAsync(theirs.TenantId, written.TicketId);
        EntKube.Web.Services.Tickets.AttachmentView seen = theirView.Should().ContainSingle().Subject;
        seen.Id.Should().Be(written.AttachmentId);
        seen.FileName.Should().Be("error.log");
        seen.Stored.Should().BeTrue();
        (await check.StorageLinks.AnyAsync(l => l.Id == ours.StorageLinkId)).Should().BeFalse("the bytes' link went with our tenant");

        // Our draft of a new ticket went with us.
        (await check.TicketDrafts.AnyAsync(d => d.Id == written.NewTicketDraftId)).Should().BeFalse();
    }

    /// <summary>
    /// A contract contact without an app is the contact for the customer's whole portfolio. So
    /// when the app a contact was named for goes with the purged tenant, the contact goes too —
    /// clearing the link would quietly make another tenant's contact for one app the contact for
    /// everything. Their contact for the whole portfolio is left exactly as it was.
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenAnotherTenantsContactIsForOneOfItsApps_DeletesThatContactRatherThanWideningIt()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        Guid forOurApp = Guid.NewGuid();
        Guid theirPortfolioContact = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.ContractContacts.AddRange(
                new ContractContact { Id = forOurApp, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId, AppId = ours.AppId, Name = "Owner of their use of our app" },
                new ContractContact { Id = theirPortfolioContact, TenantId = theirs.TenantId, CustomerId = theirs.CustomerId, Name = "Portfolio contact" });
            await ctx.SaveChangesAsync();
        }

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();
        (await check.ContractContacts.AnyAsync(c => c.Id == forOurApp)).Should().BeFalse();

        List<ContractContact> portfolio = await check.ContractContacts.AsNoTracking()
            .Where(c => c.TenantId == theirs.TenantId && c.AppId == null)
            .ToListAsync();
        portfolio.Should().ContainSingle();
        portfolio[0].Id.Should().Be(theirPortfolioContact);
    }

    /// <summary>
    /// A maintenance window or alert routing rule with no cluster means "every cluster". Another
    /// tenant's row that names one of the purged tenant's clusters is deleted with the cluster,
    /// rather than left by the database's set-null to silence or catch everything they run.
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenAnotherTenantsWindowOrRuleNamesOneOfItsClusters_DeletesItRatherThanWideningIt()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        Guid windowId = Guid.NewGuid();
        Guid ruleId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid ourCluster = await ctx.KubernetesClusters.Where(c => c.TenantId == ours.TenantId).Select(c => c.Id).SingleAsync();
            ctx.MaintenanceWindows.Add(new MaintenanceWindow
            {
                Id = windowId, TenantId = theirs.TenantId, ClusterId = ourCluster, Title = "Patch night",
                StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(2), CreatedBy = "them",
            });
            ctx.AlertRoutingRules.Add(new AlertRoutingRule { Id = ruleId, TenantId = theirs.TenantId, Name = "Silence it", MatchClusterId = ourCluster, SuppressIncident = true });
            await ctx.SaveChangesAsync();
        }

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();
        (await check.MaintenanceWindows.AnyAsync(w => w.Id == windowId)).Should().BeFalse();
        (await check.AlertRoutingRules.AnyAsync(r => r.Id == ruleId)).Should().BeFalse();
    }

    /// <summary>
    /// The same for what names a cluster by id alone. Another tenant's synthetic check filed on
    /// one of the purged tenant's clusters, and their telemetry alert rule pinned to it, go with
    /// the cluster — a check left behind would file its alert on a cluster that no longer exists,
    /// and a rule left without one would evaluate every cluster. Their RUM site stays, and only
    /// loses its link. Their vault secret that synced to our cluster stops syncing.
    /// </summary>
    [Fact]
    public async Task DeleteTenant_WhenAnotherTenantsMonitoringNamesOneOfItsClusters_RemovesItAndUnlinksTheirRumSite()
    {
        Seeded ours = await SeedTenantWithEverythingAsync("Acme", "acme", ticketNumber: 1);
        Seeded theirs = await SeedTenantWithEverythingAsync("Other", "other", ticketNumber: 2);
        Guid checkId = Guid.NewGuid();
        Guid ruleId = Guid.NewGuid();
        Guid siteId = Guid.NewGuid();
        Guid secretId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid ourCluster = await ctx.KubernetesClusters.Where(c => c.TenantId == ours.TenantId).Select(c => c.Id).SingleAsync();
            Guid theirVault = await ctx.SecretVaults.Where(v => v.TenantId == theirs.TenantId).Select(v => v.Id).SingleAsync();
            ctx.SyntheticChecks.Add(new SyntheticCheck { Id = checkId, TenantId = theirs.TenantId, ClusterId = ourCluster, Name = "Their probe", Url = "https://their.example.invalid" });
            ctx.TelemetryAlertRules.Add(new TelemetryAlertRule { Id = ruleId, TenantId = theirs.TenantId, ClusterId = ourCluster, Name = "Their error rate", Service = "api" });
            ctx.RumSites.Add(new RumSite { Id = siteId, TenantId = theirs.TenantId, ClusterId = ourCluster, Name = "Their shop", PublicKey = Guid.NewGuid().ToString("N") });
            ctx.VaultSecrets.Add(new VaultSecret
            {
                Id = secretId, VaultId = theirVault, Name = "their-db", EncryptedValue = [4, 5, 6], Nonce = new byte[12],
                SyncToKubernetes = true, KubernetesClusterId = ourCluster, KubernetesSecretName = "their-db", KubernetesNamespace = "their",
            });
            await ctx.SaveChangesAsync();
        }

        bool removed = await tenants.DeleteTenantAsync(ours.TenantId);

        removed.Should().BeTrue();

        await using ApplicationDbContext check = db.CreateContext();
        (await check.SyntheticChecks.AnyAsync(c => c.Id == checkId)).Should().BeFalse();
        (await check.TelemetryAlertRules.AnyAsync(r => r.Id == ruleId)).Should().BeFalse();
        (await check.RumSites.SingleAsync(s => s.Id == siteId)).ClusterId.Should().BeNull();

        VaultSecret secret = await check.VaultSecrets.AsNoTracking().SingleAsync(s => s.Id == secretId);
        secret.SyncToKubernetes.Should().BeFalse();
    }

    private sealed record Seeded(Guid TenantId, Guid CustomerId, Guid AppId, Guid TicketId, Guid StorageLinkId);

    /// <summary>
    /// A tenant with one row on every reference the mapping pass found — each one a constraint
    /// that blocked, or could block depending on cascade order, the purge.
    /// </summary>
    private async Task<Seeded> SeedTenantWithEverythingAsync(string name, string slug, int ticketNumber)
    {
        await using ApplicationDbContext ctx = db.CreateContext();

        // The tenant's skeleton: an environment, a customer with two apps, a cluster and a
        // person, with a role that person could be given.
        Tenant tenant = new() { Id = Guid.NewGuid(), Name = name, Slug = slug };
        Data.Environment env = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "prod" };
        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "Cust" };
        App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "billing" };
        App childApp = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "billing-worker" };
        KubernetesCluster cluster = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, EnvironmentId = env.Id,
            Name = $"{slug}-k1", ApiServerUrl = "https://k8s.example.invalid",
        };
        ClusterComponent storage = new() { Id = Guid.NewGuid(), ClusterId = cluster.Id, Name = "seaweedfs", ComponentType = "storage" };
        ClusterComponent mail = new() { Id = Guid.NewGuid(), ClusterId = cluster.Id, Name = "stalwart", ComponentType = "mail" };
        ClusterComponent ldap = new() { Id = Guid.NewGuid(), ClusterId = cluster.Id, Name = "openldap", ComponentType = "directory" };
        TenantRole role = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "Administrator" };
        ApplicationUser user = new()
        {
            Id = Guid.NewGuid().ToString(),
            UserName = $"ops@{slug}.com", NormalizedUserName = $"OPS@{slug.ToUpperInvariant()}.COM",
            Email = $"ops@{slug}.com", NormalizedEmail = $"OPS@{slug.ToUpperInvariant()}.COM",
            EmailConfirmed = true, SecurityStamp = Guid.NewGuid().ToString(),
        };

        ctx.Tenants.Add(tenant);
        ctx.Environments.Add(env);
        ctx.Customers.Add(customer);
        ctx.Apps.AddRange(app, childApp);
        ctx.KubernetesClusters.Add(cluster);
        ctx.ClusterComponents.AddRange(storage, mail, ldap);
        ctx.TenantRoles.Add(role);
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();

        // Support: a ticket against the app, mail threaded to it, time logged and authorised on
        // it, a contract contact for the app, and a ticket bridge that files into the app by
        // default with one external link to the ticket.
        Ticket ticket = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, AppId = app.Id,
            Number = ticketNumber, Title = "Billing is down",
        };
        TicketBridgeConnection bridge = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id,
            Instance = $"https://{slug}.example.invalid", DefaultAppId = app.Id,
        };

        ctx.Tickets.Add(ticket);
        ctx.TicketBridgeConnections.Add(bridge);
        await ctx.SaveChangesAsync();

        ctx.ExternalTicketLinks.Add(new ExternalTicketLink
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, TicketId = ticket.Id, ConnectionId = bridge.Id,
            Instance = bridge.Instance, ExternalId = "INC-1",
        });
        ctx.InboundMailMessages.Add(new InboundMailMessage
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, MessageId = $"<{Guid.NewGuid():N}@{slug}>",
            FromAddress = "customer@example.invalid", Subject = "Re: Billing is down",
            SentAt = DateTime.UtcNow, TicketId = ticket.Id, CustomerId = customer.Id,
        });
        ctx.TimeEntries.Add(new TimeEntry
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, AppId = app.Id, TicketId = ticket.Id,
            StartedAt = DateTime.UtcNow.AddHours(-1), EndedAt = DateTime.UtcNow, Description = "Investigated",
        });
        ctx.WorkAuthorisations.Add(new WorkAuthorisation
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, AppId = app.Id, TicketId = ticket.Id,
            Month = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), ApprovedBy = "customer",
        });
        ctx.ContractContacts.Add(new ContractContact
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, AppId = app.Id, Name = "App owner",
        });

        // An application contract on the worker app whose parent is the billing app — a
        // Restrict reference between two apps deleted in the same statement.
        ctx.ApplicationContracts.Add(new ApplicationContract
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, AppId = childApp.Id, ParentAppId = app.Id,
        });

        // A just-in-time grant: Restrict to the app, customer, environment and cluster alike.
        ctx.JitGrants.Add(new JitGrant
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, AppId = app.Id,
            EnvironmentId = env.Id, KubernetesClusterId = cluster.Id, Namespace = "billing",
            UserId = user.Id, Reason = "Incident", RequestedBy = user.Email!,
        });

        // On-call: a shift covered by a subconsultant of the customer.
        Subconsultant sub = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, CustomerId = customer.Id, Name = "Contractor" };
        OnCallSchedule schedule = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "Primary" };

        ctx.Subconsultants.Add(sub);
        ctx.OnCallSchedules.Add(schedule);
        await ctx.SaveChangesAsync();

        ctx.OnCallShifts.Add(new OnCallShift
        {
            Id = Guid.NewGuid(), ScheduleId = schedule.Id, AssigneeName = "Contractor", SubconsultantId = sub.Id,
            StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddDays(7),
        });

        // Storage: a link provisioned from a component on the cluster, and a vaulted secret
        // that belongs to that link.
        StorageLink link = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, EnvironmentId = env.Id, Name = "backups",
            ComponentId = storage.Id,
        };
        SecretVault vault = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, EncryptedDataKey = [1, 2, 3], Nonce = new byte[12] };

        ctx.StorageLinks.Add(link);
        ctx.SecretVaults.Add(vault);
        await ctx.SaveChangesAsync();

        ctx.VaultSecrets.Add(new VaultSecret
        {
            Id = Guid.NewGuid(), VaultId = vault.Id, Name = "s3-access-key", EncryptedValue = [4, 5, 6],
            Nonce = new byte[12], StorageLinkId = link.Id,
        });

        // Deployments: a parent with a child, and resources with a parent resource.
        AppDeployment deployment = new()
        {
            Id = Guid.NewGuid(), AppId = app.Id, Name = "billing-prod", EnvironmentId = env.Id,
            ClusterId = cluster.Id, Namespace = "billing",
        };

        ctx.AppDeployments.Add(deployment);
        await ctx.SaveChangesAsync();

        ctx.AppDeployments.Add(new AppDeployment
        {
            Id = Guid.NewGuid(), AppId = app.Id, Name = "billing-prod-child", EnvironmentId = env.Id,
            ClusterId = cluster.Id, Namespace = "billing", ParentDeploymentId = deployment.Id,
        });

        DeploymentResource parentResource = new()
        {
            Id = Guid.NewGuid(), DeploymentId = deployment.Id, Group = "apps", Version = "v1", Kind = "Deployment", Name = "billing",
        };

        ctx.DeploymentResources.Add(parentResource);
        await ctx.SaveChangesAsync();

        ctx.DeploymentResources.Add(new DeploymentResource
        {
            Id = Guid.NewGuid(), DeploymentId = deployment.Id, Group = "apps", Version = "v1", Kind = "ReplicaSet",
            Name = "billing-abc", ParentResourceId = parentResource.Id,
        });

        // Elasticsearch on the cluster: a user bound to the deployment, and a second ES cluster
        // on the same Kubernetes cluster that searches the first as a remote.
        ElasticsearchCluster logs = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, KubernetesClusterId = cluster.Id, Name = "logs", Namespace = "elastic",
        };
        ElasticsearchCluster search = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, KubernetesClusterId = cluster.Id, Name = "search", Namespace = "elastic",
        };
        ElasticsearchUser esUser = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, ElasticsearchClusterId = logs.Id, Username = "billing", IndexPattern = "billing-*",
        };

        ctx.ElasticsearchClusters.AddRange(logs, search);
        await ctx.SaveChangesAsync();

        ctx.ElasticsearchUsers.Add(esUser);
        await ctx.SaveChangesAsync();

        ctx.ElasticsearchBindings.Add(new ElasticsearchBinding
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, ElasticsearchClusterId = logs.Id, AppDeploymentId = deployment.Id,
            ElasticsearchUserId = esUser.Id, KubernetesSecretName = "billing-es",
        });
        ctx.ElasticsearchRemoteLinks.Add(new ElasticsearchRemoteLink
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, LocalClusterId = search.Id, RemoteClusterId = logs.Id, Alias = "logs",
        });

        // Mail on the cluster: a domain and an account in it.
        StalwartComponentConfig stalwart = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, ClusterComponentId = mail.Id, Hostname = $"mail.{slug}.example.invalid",
        };
        StalwartMailDomain domain = new() { Id = Guid.NewGuid(), ConfigId = stalwart.Id, Name = $"{slug}.example.invalid" };

        ctx.StalwartComponentConfigs.Add(stalwart);
        ctx.StalwartMailDomains.Add(domain);
        await ctx.SaveChangesAsync();

        ctx.StalwartMailAccounts.Add(new StalwartMailAccount
        {
            Id = Guid.NewGuid(), ConfigId = stalwart.Id, DomainId = domain.Id, LocalPart = "support",
        });

        // A directory on the cluster: a user who is a member of a group.
        OpenLdapComponentConfig directory = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, ClusterComponentId = ldap.Id, BaseDn = $"dc={slug},dc=invalid",
        };
        OpenLdapUser ldapUser = new() { Id = Guid.NewGuid(), ConfigId = directory.Id, Uid = "jdoe", Cn = "Jane Doe" };
        OpenLdapGroup ldapGroup = new() { Id = Guid.NewGuid(), ConfigId = directory.Id, Cn = "admins" };

        ctx.OpenLdapComponentConfigs.Add(directory);
        await ctx.SaveChangesAsync();

        ctx.OpenLdapUsers.Add(ldapUser);
        ctx.OpenLdapGroups.Add(ldapGroup);
        await ctx.SaveChangesAsync();

        ctx.OpenLdapGroupMembers.Add(new OpenLdapGroupMember { Id = Guid.NewGuid(), GroupId = ldapGroup.Id, UserId = ldapUser.Id });

        // Identity and git: an external group mapped to the role, and a trusted host recorded
        // against one of the tenant's repositories.
        ctx.ExternalGroupMappings.Add(new ExternalGroupMapping
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, RoleId = role.Id, ExternalGroup = "ops",
        });

        GitRepository repo = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "infra", Url = "git@git.example.invalid:infra.git" };
        repo.KnownHosts.Add(new GitKnownHost
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, Hostname = "git.example.invalid", Fingerprint = "SHA256:abc", KeyType = "ssh-ed25519",
        });
        ctx.GitRepositories.Add(repo);

        await ctx.SaveChangesAsync();
        return new Seeded(tenant.Id, customer.Id, app.Id, ticket.Id, link.Id);
    }
}
