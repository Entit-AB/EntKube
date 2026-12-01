using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.Contracts;
using EntKube.Web.Services.Support;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.Tickets;

/// <summary>Where a ticket stands against every §14 clock at once.</summary>
/// <param name="Ticket">The ticket itself.</param>
/// <param name="Response">Response time — the only clock §14.6 attaches a penalty to.</param>
/// <param name="Resolution">Resolution time, which §14.4 calls a goal.</param>
/// <param name="EscalationDue">When §14.5 escalation to level 2 falls due, if it applies.</param>
/// <param name="IncidentReportDue">For a closed P1, when §14.6's written report is due.</param>
/// <param name="UpdateDue">
/// When §14.4's next status update falls due — hourly on a P1, four-hourly on a P2.
///
/// <para>The interval was in the SLA table from the beginning and nothing ever read it, so
/// the obligation existed on paper and nowhere else. A customer's experience of a P1 that
/// nobody is reminded to report on is silence.</para>
/// </param>
/// <param name="LastUpdateAt">When the customer was last told anything.</param>
public readonly record struct TicketSlaStatus(
    Ticket Ticket,
    ClockStatus Response,
    ClockStatus Resolution,
    DateTime? EscalationDue,
    DateTime? IncidentReportDue,
    DateTime? UpdateDue,
    DateTime LastUpdateAt)
{
    /// <summary>
    /// Whether this counts as a deviation for §14.6. Only a missed response time on a P1 or
    /// P2 does, only when it has not been excluded with a documented reason, and only when
    /// the agreement's times applied at all.
    ///
    /// <para>That last condition is §4.1's: before the start protocol is signed there is no
    /// guaranteed response to miss. It was written on the field and nowhere else, so an
    /// application still being on-boarded was measured against targets nobody had agreed
    /// to — and §14.6 turns a deviation into ten percent of the window fee.</para>
    /// </summary>
    public bool IsPenaltyDeviation =>
        Ticket.SlaApplied
        && !Ticket.ExcludedFromSla
        && Response.Breached
        && TicketSla.ResponseBreachCarriesPenalty(Ticket.Priority);

    /// <summary>
    /// Whether the agreement's times were only advisory when this arrived — §4.1's
    /// best-effort period. Shown rather than hidden: the clocks are still worth running,
    /// and a red one that carries no penalty should say which it is.
    /// </summary>
    public bool BestEffortOnly => !Ticket.SlaApplied;

    /// <summary>Whether §14.4's update is overdue as of the moment the status was taken.</summary>
    public bool UpdateOverdue(DateTime now) => UpdateDue is DateTime due && due <= now;

    /// <summary>
    /// Whether §14.6's written report for a closed P1 is still owed, and the five working
    /// days have run out.
    /// </summary>
    public bool IncidentReportOverdue(DateTime now) =>
        IncidentReportDue is DateTime due
        && due <= now
        && Ticket.IncidentReportDeliveredAt is null;
}

/// <summary>
/// Registers and moves tickets, and answers where each one stands against §14.
///
/// <para><b>Everything that changes a ticket also writes an event.</b> §14.6 makes the
/// portal's timestamps the record between the parties, so the history is not a convenience
/// log — it is the evidence that a response was made when we say it was. Nothing here
/// edits an event after the fact.</para>
/// </summary>
public class TicketService(
    IDbContextFactory<SupportDbContext> dbFactory,
    ContractService contracts,
    // Required, not optional, and called from inside CreateAsync rather than left to
    // callers. A ticket arrives by three routes — the portal, the mailbox and monitoring —
    // and "remember to tell somebody" at three call sites is how it ends up done at none.
    // Tests that do not care pass a notifier that says nothing.
    TicketNotifier notifier,
    // Optional, and the one dependency here that is. A tenant with nobody on its support
    // roster is an ordinary tenant, and a test that is not about the rota should not have to
    // build one — absent, a ticket simply opens unassigned, exactly as every ticket did
    // before the roster existed.
    SupportDutyService? duty = null,
    // Also optional, and for the same reason. What it records is why a ticket opened
    // unassigned, which is the one outcome here that leaves no mark of its own.
    ILogger<TicketService>? logger = null)
{
    /// <summary>
    /// Registers a ticket and starts its clocks.
    ///
    /// <para>Three §14 rules are applied here rather than left to the caller: the support
    /// window and the clock start come from the application's Annex A and §9.1, the
    /// customer's proposed priority stands until the first assessment (§14.3), and a P1
    /// arriving outside the bought window is marked as a call-out (§13).</para>
    /// </summary>
    public async Task<Ticket> CreateAsync(
        Guid tenantId,
        Guid customerId,
        Guid? appId,
        string title,
        string description,
        TicketChannel channel,
        TicketPriority? proposedPriority,
        DateTime reportedAt,
        string? requestedBy = null,
        string? requestedByEmail = null,
        Guid? alertIncidentId = null,
        string? descriptionHtml = null,
        CancellationToken ct = default)
    {
        (SupportWindow window, bool windowKnown, bool slaApplied) =
            await ResolveCoverAsync(tenantId, appId, reportedAt, ct);

        // §14.3: the customer proposes, we confirm at the first assessment. Until then their
        // view stands for P1 and P2, so the proposal is simply adopted and the confirmation
        // is a separate, recorded act.
        TicketPriority priority = proposedPriority ?? TicketPriority.P3;

        bool open = BusinessCalendar.IsOpen(reportedAt, window);

        Ticket ticket = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CustomerId = customerId,
            AppId = appId,
            Title = title,
            Description = description,
            DescriptionHtml = string.IsNullOrWhiteSpace(descriptionHtml) || RichText.IsEmpty(descriptionHtml) ? null : RichText.Sanitize(descriptionHtml),
            Channel = channel,
            Status = TicketStatus.New,
            ProposedPriority = proposedPriority,
            Priority = priority,
            PriorityEffectiveFrom = reportedAt,
            ReportedAt = reportedAt,

            // §9.1: registered on arrival, but the clock starts when the window next opens.
            ClockStartsAt = open ? reportedAt : BusinessCalendar.NextOpening(reportedAt, window),
            SupportWindow = window,
            SlaApplied = slaApplied,

            // §13: a P1 worked outside the bought window is a call-out, billed at the
            // callout rate with a two-hour minimum.
            IsCallout = priority == TicketPriority.P1 && !open,

            RequestedBy = requestedBy,
            RequestedByEmail = requestedByEmail,
            AlertIncidentId = alertIncidentId,
        };

        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        ticket.Number = await NextNumberAsync(db, ct);

        ticket.Events.Add(Event(ticket.Id, TicketEventKind.Created, reportedAt, requestedBy,
            channel == TicketChannel.Monitoring
                ? "Opened by monitoring; reported at the time of the alarm (§14.3)."
                : $"Registered via {channel}."));

        if (proposedPriority is not null)
        {
            ticket.Events.Add(Event(ticket.Id, TicketEventKind.PriorityProposed, reportedAt, requestedBy,
                $"Customer proposed {proposedPriority}."));
        }

        if (!windowKnown && appId is not null)
        {
            // Registering the ticket matters more than knowing the terms, but a default that
            // nobody agreed to must not pass silently: S1 is the narrowest window, so it is
            // also the most generous assumption to make against ourselves.
            ticket.Events.Add(Event(ticket.Id, TicketEventKind.Note, reportedAt, null,
                "No support window in force for this application; assumed S1 for SLA purposes.",
                customerVisible: false));
        }

        if (!open)
        {
            ticket.Events.Add(Event(ticket.Id, TicketEventKind.Note, reportedAt, null,
                $"Arrived outside the {window} support window; response time counts from "
                + $"{ticket.ClockStartsAt:yyyy-MM-dd HH:mm} UTC (§9.1)."));
        }

        db.Tickets.Add(ticket);
        await db.SaveChangesAsync(ct);

        DateTime? responseDue = TicketClock.Response(
            ticket.ClockStartsAt, ticket.PriorityEffectiveFrom, ticket.Priority, window,
            firstResponseAt: null, now: reportedAt).Deadline;

        // After the save, deliberately: the ticket exists whether or not anybody can be
        // reached, and AnnounceAsync never throws.
        await notifier.AnnounceAsync(ticket, window, responseDue, ct);

        await AssignOnArrivalAsync(ticket, window, responseDue, ct);

        return ticket;
    }

    /// <summary>
    /// Hands a new ticket to whoever's turn it is, when anybody is taking work.
    ///
    /// <para><b>Why at the door rather than when somebody opens the queue.</b> The queue
    /// being read is the thing that was never guaranteed. A ticket that arrives at 02:00
    /// with nobody's name on it waits for the morning; the same ticket assigned on arrival
    /// has reached a particular person's mailbox, which is also what gives them something
    /// to reply to.</para>
    ///
    /// <para><b>Why an unassigned ticket is still a normal outcome.</b> A tenant that has
    /// enrolled nobody, or whose whole team is standing down, gets exactly what it got
    /// before: a ticket in the queue. What this must never do is assign to somebody who is
    /// not there, because the mail then goes to a mailbox nobody is reading and the ticket
    /// looks handled.</para>
    ///
    /// <para>Never throws, for the same reason as the announcement: the ticket stands.</para>
    /// </summary>
    private async Task AssignOnArrivalAsync(
        Ticket ticket, SupportWindow window, DateTime? responseDue, CancellationToken ct)
    {
        if (duty is null)
        {
            return;
        }

        try
        {
            SupportTechnician? next = await duty.NextAsync(ticket.TenantId, ct: ct);

            if (next is not { } technician)
            {
                return;
            }

            await AssignAsync(
                ticket.TenantId, ticket.Id, technician.Name, SupportDutyService.RoundRobinActor,
                DateTime.UtcNow, technician.UserId, technician.Email, window, responseDue, ct);

            ticket.Assignee = technician.Name;
            ticket.AssigneeUserId = technician.UserId;
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex, "Could not assign ticket #{Number} on arrival; it stays unassigned.",
                ticket.Number);
        }
    }

    /// <summary>
    /// Where a ticket ended up, and what changed about it on the way.
    /// </summary>
    /// <param name="Ticket">The ticket as it now stands.</param>
    /// <param name="WindowChanged">
    /// Whether the destination application is covered by different support hours. The one
    /// consequence a person has to be told about, because every §14.4 clock is measured
    /// inside it and the customer was quoted a deadline computed in the old one.
    /// </param>
    public readonly record struct TicketMove(Ticket Ticket, bool WindowChanged);

    /// <summary>
    /// Moves a ticket to another customer's application — including one belonging to
    /// another tenant.
    ///
    /// <para><b>Why across tenants at all.</b> A support address takes what it is sent. An
    /// operator reads a report and finds it is about an application run for somebody else's
    /// customer entirely, and the choice is to move it or to retype it — and retyping loses
    /// the arrival time §14.3 counts from, the history §14.6 makes evidence, and the number
    /// the customer was already told to quote.</para>
    ///
    /// <para><b>The number never changes.</b> It has been sent to the reporter with an
    /// instruction to keep it in the subject for as long as the ticket is open, and it is
    /// the only identifying part of the Message-Id their client will thread on. That is why
    /// <see cref="NextNumberAsync"/> allocates across the installation: so a number is free
    /// wherever a ticket is moved to. A move that would collide with an older, per-tenant
    /// number is refused rather than renumbered — the reference is worth more than the
    /// move.</para>
    ///
    /// <para><b>The cover is re-derived, the record is not.</b> The support window, whether
    /// §4.1's guarantee applies and whether a P1 is a §13 call-out all come from the
    /// destination application's agreement, because holding one customer to another's terms
    /// is the whole error a move is fixing. What already happened is left alone: the
    /// reporting time, the history, the priority and its effective date all stand, and the
    /// clock start is only re-derived while nothing has been measured against it yet.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket is being moved — the <b>source</b>, not the destination.
    ///
    /// <para>⚠️ The destination stays deliberately cross-tenant: <paramref name="toCustomerId"/>
    /// may be in any tenant, which is the whole point of a move, and the checks that matter
    /// there are already below (the application must belong to the destination customer, and
    /// the number must not collide in the destination tenant). What this adds is that the
    /// ticket being moved has to be one we were sent. An operator notices a misfiled report
    /// because it arrived in their own queue; moving a ticket out of a queue we cannot see is
    /// a different act, and not one the reasoning above covers.</para>
    /// </param>
    /// <param name="ticketId">The ticket to move.</param>
    /// <param name="toCustomerId">The customer it belongs to, in any tenant.</param>
    /// <param name="toAppId">
    /// Their application, or null for none. Null is a real answer — a report can arrive
    /// before anybody knows which application it is about.
    /// </param>
    /// <param name="actor">Who moved it. Lands on the history.</param>
    /// <param name="reason">Why, in their words. Recorded, because the move changes terms.</param>
    /// <param name="at">When the move was made.</param>
    public async Task<TicketMove?> MoveAsync(
        Guid tenantId,
        Guid ticketId,
        Guid toCustomerId,
        Guid? toAppId,
        string? actor,
        string? reason,
        DateTime at,
        CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        Customer? destination = await db.Customers
            .Include(c => c.Tenant)
            .FirstOrDefaultAsync(c => c.Id == toCustomerId, ct);

        if (destination is null)
        {
            throw new InvalidOperationException("There is no such customer.");
        }

        App? app = null;

        if (toAppId is Guid appId)
        {
            app = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);

            // The one combination that would be silently wrong rather than obviously wrong:
            // a real application belonging to somebody else, on a ticket that now reads as
            // this customer's.
            if (app is null || app.CustomerId != toCustomerId)
            {
                throw new InvalidOperationException(
                    $"That application does not belong to {destination.Name}.");
            }
        }

        if (ticket.CustomerId == toCustomerId && ticket.AppId == toAppId)
        {
            return new TicketMove(ticket, WindowChanged: false);
        }

        // Numbers are allocated across the installation, so this can only bite on one
        // issued before that was true. Refusing is the honest answer: the alternative is
        // renumbering a ticket whose number is already in the customer's inbox.
        bool numberTaken = await db.Tickets.AnyAsync(
            t => t.TenantId == destination.TenantId
                 && t.Number == ticket.Number
                 && t.Id != ticket.Id,
            ct);

        if (numberTaken)
        {
            throw new InvalidOperationException(
                $"{destination.Tenant.Name} already has a ticket #{ticket.Number}, and this "
                + "one's number cannot change — the customer has been told to quote it. Move "
                + "the other ticket, or handle this one where it is.");
        }

        string from = await DescribeWhereAsync(db, ticket, ct);

        (SupportWindow window, bool windowKnown, bool slaApplied) =
            await ResolveCoverAsync(destination.TenantId, toAppId, ticket.ReportedAt, ct);

        bool windowChanged = window != ticket.SupportWindow;

        if (destination.TenantId != ticket.TenantId)
        {
            // Links join tickets of one tenant. Carried across, each side would show the
            // other tenant's ticket title to people who cannot otherwise see it.
            List<TicketLink> links = await db.TicketLinks
                .Where(l => l.FromTicketId == ticket.Id || l.ToTicketId == ticket.Id)
                .ToListAsync(ct);

            if (links.Count > 0)
            {
                db.TicketLinks.RemoveRange(links);
                db.TicketEvents.Add(Event(
                    ticket.Id, TicketEventKind.Linked, at, actor,
                    $"{links.Count} link(s) to other tickets removed by the move to another tenant.",
                    customerVisible: false));
            }

            await TakeAlongWhatIsWrittenOnItAsync(db, ticket.Id, destination.TenantId, ct);
        }

        ticket.TenantId = destination.TenantId;
        ticket.CustomerId = toCustomerId;
        ticket.AppId = toAppId;
        ticket.SupportWindow = window;
        ticket.SlaApplied = slaApplied;

        // Only while nothing has been measured against it. §14.6 makes these timestamps the
        // record between the parties, and a clock start moved under a response already given
        // would rewrite whether that response was late.
        if (ticket.FirstResponseAt is null)
        {
            bool open = BusinessCalendar.IsOpen(ticket.ReportedAt, window);

            ticket.ClockStartsAt =
                open ? ticket.ReportedAt : BusinessCalendar.NextOpening(ticket.ReportedAt, window);

            // §13 follows the window it is measured against, for the same reason.
            ticket.IsCallout = ticket.Priority == TicketPriority.P1 && !open;
        }

        string to = await DescribeWhereAsync(db, ticket, ct);

        // Not customer-visible. The portal shows this history to whoever the ticket now
        // belongs to, and where it came from names another customer of ours.
        db.TicketEvents.Add(Event(
            ticket.Id, TicketEventKind.Moved, at, actor,
            string.IsNullOrWhiteSpace(reason)
                ? $"Moved from {from} to {to}."
                : $"Moved from {from} to {to}: {reason}",
            customerVisible: false));

        if (windowChanged)
        {
            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Note, at, actor,
                $"Support hours are now {TicketAcknowledgement.Describe(window)} under the "
                + "destination agreement; every §14.4 clock on this ticket is counted inside "
                + "them from here.",
                customerVisible: false));
        }

        if (!windowKnown && toAppId is not null)
        {
            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Note, at, null,
                "No support window in force for the destination application; assumed S1 for "
                + "SLA purposes.",
                customerVisible: false));
        }

        // The mail this came in on follows the ticket, so that a reply is analysed against
        // the customer who owns it now — their applications, their hour bank, their open
        // tickets. The tenant on the message is left alone: it says which mailbox the
        // message physically arrived in, which the move does not change.
        foreach (InboundMailMessage message in
            await db.InboundMailMessages.Where(m => m.TicketId == ticket.Id).ToListAsync(ct))
        {
            message.CustomerId = toCustomerId;
        }

        await db.SaveChangesAsync(ct);

        return new TicketMove(ticket, windowChanged);
    }

    /// <summary>
    /// A ticket moving to another tenant takes along what is written on it. Its attachments,
    /// drafts, notifications, who is looking at it, highlights and issue links each carry the
    /// tenant they were written in as a column of their own, and every read of them asks by that
    /// column — so left behind, the destination could not see them, and purging the tenant the
    /// ticket left would delete them. They are rewritten here, tracked, so they are saved in the
    /// same breath as the ticket itself.
    ///
    /// <para><b>What stays behind, deliberately.</b> An attachment's bytes stay where they were
    /// stored, in the source tenant's bucket behind the source tenant's storage link: the row
    /// moves, the object does not, and the object store reaches a link only through the tenant
    /// asking — so the destination sees the file's name and size but cannot open it, and once the
    /// source tenant is purged nobody can. An attachment that came with a mail stays with that
    /// mail, which says which mailbox it arrived in; the destination still lists it, because a
    /// ticket's files are admitted by whose ticket it is (TicketAttachmentService.ForTicketAsync),
    /// not by the tenant on the file. And the source tenant's own records ABOUT
    /// the ticket stay its own: the knowledge-base answers it gave on it, its bridge's external
    /// link, the time it logged and the work its customer authorised.</para>
    /// </summary>
    private static async Task TakeAlongWhatIsWrittenOnItAsync(
        SupportDbContext db, Guid ticketId, Guid toTenantId, CancellationToken ct)
    {
        foreach (TicketAttachment attachment in await db.TicketAttachments.Where(a => a.TicketId == ticketId).ToListAsync(ct))
        {
            attachment.TenantId = toTenantId;
        }

        foreach (TicketDraft draft in await db.TicketDrafts.Where(d => d.TicketId == ticketId).ToListAsync(ct))
        {
            draft.TenantId = toTenantId;
        }

        foreach (UserNotification notification in await db.UserNotifications.Where(n => n.TicketId == ticketId).ToListAsync(ct))
        {
            notification.TenantId = toTenantId;
        }

        foreach (TicketPresence presence in await db.TicketPresences.Where(p => p.TicketId == ticketId).ToListAsync(ct))
        {
            presence.TenantId = toTenantId;
        }

        // Highlights hang off the ticket's history entries rather than the ticket itself.
        foreach (TicketHighlight highlight in await db.TicketHighlights.Where(h => h.Event.TicketId == ticketId).ToListAsync(ct))
        {
            highlight.TenantId = toTenantId;
        }

        foreach (TicketIssueLink issueLink in await db.TicketIssueLinks.Where(l => l.TicketId == ticketId).ToListAsync(ct))
        {
            issueLink.TenantId = toTenantId;
        }
    }

    /// <summary>Where a ticket sits, in the words the history should use.</summary>
    private static async Task<string> DescribeWhereAsync(
        SupportDbContext db, Ticket ticket, CancellationToken ct)
    {
        string tenant = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == ticket.TenantId).Select(t => t.Name).FirstOrDefaultAsync(ct)
            ?? "an unknown tenant";

        string customer = await db.Customers.AsNoTracking()
            .Where(c => c.Id == ticket.CustomerId).Select(c => c.Name).FirstOrDefaultAsync(ct)
            ?? "an unknown customer";

        string? app = ticket.AppId is Guid appId
            ? await db.Apps.AsNoTracking()
                .Where(a => a.Id == appId).Select(a => a.Name).FirstOrDefaultAsync(ct)
            : null;

        return app is null
            ? $"{tenant} / {customer} (no application)"
            : $"{tenant} / {customer} / {app}";
    }

    /// <summary>
    /// The first assessment: confirms the priority or changes it, with the written reason
    /// §14.3 requires. A change restarts the targets from this moment.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> ConfirmPriorityAsync(
        Guid tenantId, Guid ticketId, TicketPriority priority, string reason, string? actor,
        DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null)
        {
            return null;
        }

        bool changed = ticket.Priority != priority;

        if (changed)
        {
            // §14.3: the new priority's targets are counted from the reprioritisation, not
            // from registration.
            ticket.PriorityEffectiveFrom = at;
        }

        TicketPriority previous = ticket.Priority;
        ticket.Priority = priority;
        ticket.PriorityReason = reason;
        ticket.PriorityConfirmedBy = actor;
        ticket.PriorityConfirmedAt = at;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(
            ticket.Id,
            changed ? TicketEventKind.Reprioritised : TicketEventKind.PriorityConfirmed,
            at, actor,
            changed ? $"{previous} → {priority}. {reason}" : $"Confirmed as {priority}. {reason}"));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Sends one of our own people's answer to the customer and puts it on the history.
    ///
    /// <para><b>Why this also stops §14.4's response clock.</b> The clock measures the time
    /// until the customer hears an assessment from a person. The arrival receipt deliberately
    /// does not discharge it — it is a fact about the past with nobody's name on it — but
    /// this is somebody at ENTIT writing to them about their fault, which is the thing the
    /// clock was waiting for. Leaving it running would make us late for having answered.</para>
    ///
    /// <para><b>And why a reply that reached nobody is recorded differently.</b> §14.6 makes
    /// the history the record between the parties. An event saying we answered, written when
    /// the relay refused the message, is a false record in the one document that is supposed
    /// to settle disputes — so it goes down as a failure, visible only to us, and the clock
    /// is left running because the customer is still waiting.</para>
    /// </summary>
    /// <param name="said">What goes to the customer. Already cut to what was meant for them.</param>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> ReplyToCustomerAsync(
        Guid tenantId, Guid ticketId, string said, string? actor, DateTime at, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(said))
        {
            // Nothing to send. Guarded here as well as at the caller, because an empty mail
            // to a customer in our name is worse than a message left in the queue.
            throw new ArgumentException("A reply to the customer cannot be empty.", nameof(said));
        }

        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        List<string> reached = await notifier.ReplyToCustomerAsync(ticket, said, ct);

        if (reached.Count == 0)
        {
            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Note, at, actor,
                $"A reply to the customer could not be sent, so they have not heard it. "
                + $"What was written:\n\n{said}",
                customerVisible: false));

            await db.SaveChangesAsync(ct);
            return ticket;
        }

        db.TicketEvents.Add(Event(
            ticket.Id, TicketEventKind.Note, at, actor,
            $"Replied to {string.Join(", ", reached)}:\n\n{said}",
            customerVisible: true));

        if (ticket.FirstResponseAt is null)
        {
            ticket.FirstResponseAt = at;
            ticket.Status = TicketStatus.InProgress;

            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Responded, at, actor,
                "First response given by replying to the customer (§14.4)."));
        }

        ticket.UpdatedAt = at;

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Records the first response — confirmed, assessed, work begun (§14.4). Only the first
    /// one counts; calling it again leaves the original timestamp alone.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> RecordResponseAsync(
        Guid tenantId, Guid ticketId, string? actor, DateTime at, string? note = null, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null || ticket.FirstResponseAt is not null)
        {
            return ticket;
        }

        ticket.FirstResponseAt = at;
        ticket.Status = TicketStatus.InProgress;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Responded, at, actor,
            note ?? "First assessment made and work begun."));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Stops the resolution clock because the ticket is waiting on somebody we do not
    /// control. §14.4 requires the wait to be documented with its time and the party.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<TicketPause?> StartPauseAsync(
        Guid tenantId, Guid ticketId, WaitingOn waitingOn, string? party, string reason, string? actor,
        DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null || ticket.Pauses.Any(p => p.EndedAt is null))
        {
            // Already paused: a second open pause would subtract the same period twice.
            return null;
        }

        TicketPause pause = new()
        {
            Id = Guid.NewGuid(),
            TicketId = ticketId,
            StartedAt = at,
            WaitingOn = waitingOn,
            Party = party,
            Reason = reason,
            RecordedBy = actor,
        };

        ticket.Status = TicketStatus.Waiting;
        ticket.UpdatedAt = at;

        db.TicketPauses.Add(pause);
        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.PauseStarted, at, actor,
            $"Waiting on {Describe(waitingOn)}{(party is null ? "" : $" ({party})")}: {reason}"));

        await db.SaveChangesAsync(ct);
        return pause;
    }

    /// <summary>Restarts the resolution clock — the party answered.</summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> EndPauseAsync(
        Guid tenantId, Guid ticketId, string? actor, DateTime at, string? note = null, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        TicketPause? open = ticket?.Pauses.FirstOrDefault(p => p.EndedAt is null);
        if (ticket is null || open is null)
        {
            return ticket;
        }

        open.EndedAt = at;
        ticket.Status = ticket.FirstResponseAt is null ? TicketStatus.New : TicketStatus.InProgress;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.PauseEnded, at, actor,
            note ?? $"{Describe(open.WaitingOn)} answered; the clock resumes."));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Resolves the ticket — service restored, or a workaround the customer accepted
    /// (§14.4). Any open pause is closed at the same instant, since nothing is being waited
    /// for any more.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> ResolveAsync(
        Guid tenantId, Guid ticketId, string resolution, string? actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        foreach (TicketPause pause in ticket.Pauses.Where(p => p.EndedAt is null))
        {
            pause.EndedAt = at;
        }

        ticket.Status = TicketStatus.Resolved;
        ticket.ResolvedAt = at;
        ticket.Resolution = resolution;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Resolved, at, actor, resolution));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> CloseAsync(
        Guid tenantId, Guid ticketId, string? actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null)
        {
            return null;
        }

        if (ticket.Status == TicketStatus.Merged)
        {
            // Already terminal, and closing it would overwrite the moment it was merged.
            return ticket;
        }

        ticket.Status = TicketStatus.Closed;
        ticket.ClosedAt = at;
        ticket.ResolvedAt ??= at;
        ticket.ReminderAt = null;
        ticket.AutoCloseAt = null;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Closed, at, actor, "Closed."));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// §14.4: the fault lies in a system outside the agreement. The investigation is
    /// documented, the time is still billable, and it does not count as an SLA deviation.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> RejectAsync(
        Guid tenantId, Guid ticketId, string reason, string? actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null)
        {
            return null;
        }

        ticket.Status = TicketStatus.Rejected;
        ticket.ClosedAt = at;
        ticket.ReminderAt = null;
        ticket.AutoCloseAt = null;
        ticket.Resolution = reason;
        ticket.ExcludedFromSla = true;
        ticket.SlaExclusionReason = $"Rejected under §14.4 — the fault lay outside the agreement. {reason}";
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Rejected, at, actor, reason));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Reopens a ticket the customer does not accept as resolved.
    ///
    /// <para>§14.4 resolves a P1 or P2 only when service is restored <em>or the customer has
    /// accepted a workaround</em>, so the customer saying otherwise has to be able to undo
    /// it. The resolution clock resumes from where it stopped rather than restarting: the
    /// time already spent was still spent.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> ReopenAsync(
        Guid tenantId, Guid ticketId, string reason, string? actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null)
        {
            return null;
        }

        if (ticket.Status == TicketStatus.Merged)
        {
            // Its matter lives on the ticket it was merged into; reopening the duplicate would
            // make two places to answer again, which is what the merge undid.
            throw new InvalidOperationException(
                "This ticket was merged into another one. Reopen that ticket instead.");
        }

        ticket.Status = TicketStatus.InProgress;
        ticket.ResolvedAt = null;
        ticket.ClosedAt = null;
        ticket.AutoCloseAt = null;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Note, at, actor,
            $"Reopened — the customer does not accept this as resolved. {reason}"));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>Adds a note or a status update to the record.</summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    /// <returns>
    /// Whether the event was written. ⚠️ <b>This used to be <c>void</c>, and the refusal below
    /// was therefore indistinguishable from success at every call site.</b> A customer's reply
    /// to a ticket that had been moved to another tenant was dropped here and the caller went on
    /// to mark the message handled, so the reply left the triage queue and landed nowhere while
    /// the inbox stated it had been filed. Refusing is right; refusing silently was not.
    /// </returns>
    public async Task<bool> AddEventAsync(
        Guid tenantId, Guid ticketId, TicketEventKind kind, string detail, string? actor, DateTime at,
        bool customerVisible = true, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // ⚠️ This writes without reading, which is why there was no lookup here to scope — and
        // why a scan for by-id LOOKUPS could never have found it. The event is customer-visible
        // by default, so unscoped it appended text to any ticket in the installation.
        bool ticketIsTenants = await db.Tickets
            .AnyAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (!ticketIsTenants)
        {
            return false;
        }

        db.TicketEvents.Add(Event(ticketId, kind, at, actor, detail, customerVisible));
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Files an arrived mail on a ticket (helpdesk phase 8): its text as the entry's
    /// <see cref="TicketEvent.Detail"/>, exactly as before, and — when the mail had HTML — the
    /// sanitised HTML beside it for display, headed with who sent it. Customer-visible, as a mail
    /// from the customer's side is.
    /// </summary>
    public async Task<bool> AddMailEntryAsync(
        Guid tenantId, Guid ticketId, string fromAddress, string text, string? html, string? actor, DateTime at,
        CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        if (!await db.Tickets.AnyAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct))
        {
            return false;
        }

        string? safe = string.IsNullOrWhiteSpace(html) ? null : RichText.Sanitize(html);

        if (safe is not null && RichText.IsEmpty(safe))
        {
            safe = null;
        }

        db.TicketEvents.Add(Event(ticketId, TicketEventKind.Note, at, actor, $"From {fromAddress}: {text}", customerVisible: true,
            safe is null ? null : $"<p>From {System.Net.WebUtility.HtmlEncode(fromAddress)}:</p>{safe}"));
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>How long after writing it an internal note may be deleted by its author (decision 5).</summary>
    public static readonly TimeSpan NoteDeleteWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Adds a note written in the editor (helpdesk phase 7). The HTML is sanitised here and kept as
    /// <see cref="TicketEvent.DetailHtml"/>; its text goes in <see cref="TicketEvent.Detail"/>, which
    /// is what search, digests, mentions' mail and the portal read. <paramref name="trailer"/> is
    /// plain text appended to both — who was mentioned.
    /// </summary>
    /// <returns>The entry's id, or null when the ticket is not the tenant's.</returns>
    public async Task<Guid?> AddNoteAsync(
        Guid tenantId, Guid ticketId, string html, string? actor, string? actorUserId, DateTime at,
        bool customerVisible, string? trailer = null, CancellationToken ct = default)
    {
        string safe = RichText.Sanitize(html);

        if (RichText.IsEmpty(safe))
        {
            throw new ArgumentException("The note is empty.", nameof(html));
        }

        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        if (!await db.Tickets.AnyAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct))
        {
            return null;
        }

        string text = RichText.ToText(safe);

        if (!string.IsNullOrWhiteSpace(trailer))
        {
            text = $"{text}\n\n{trailer.Trim()}";
            safe = $"{safe}<p>{System.Net.WebUtility.HtmlEncode(trailer.Trim())}</p>";
        }

        TicketEvent entry = Event(ticketId, TicketEventKind.Note, at, actor, text, customerVisible, safe);
        entry.ActorUserId = actorUserId;
        db.TicketEvents.Add(entry);
        await db.SaveChangesAsync(ct);
        return entry.Id;
    }

    /// <summary>
    /// Whether <paramref name="userId"/> may delete this entry now: an internal note, written by
    /// them, at most <see cref="NoteDeleteWindow"/> ago (decision 5). A customer-visible entry may
    /// already have been read or mailed and is part of the §14.3 record, so it never qualifies.
    /// </summary>
    public static bool CanDeleteNote(TicketEvent entry, string? userId, DateTime now) =>
        entry.Kind == TicketEventKind.Note
        && !entry.CustomerVisible
        && userId is not null
        && entry.ActorUserId == userId
        && now - (entry.RecordedAt ?? entry.At) <= NoteDeleteWindow;

    /// <summary>
    /// Deletes an internal note, by its author, within ten minutes of writing it (decision 5).
    /// Highlights on it go with it; files added with it stay on the ticket, no longer tied to it.
    /// </summary>
    /// <exception cref="InvalidOperationException">Why it may not be deleted.</exception>
    public async Task DeleteNoteAsync(Guid tenantId, Guid entryId, string userId, DateTime now, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        TicketEvent entry = await db.TicketEvents
            .FirstOrDefaultAsync(e => e.Id == entryId && e.Ticket.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("There is no such entry here.");

        if (!CanDeleteNote(entry, userId, now))
        {
            throw new InvalidOperationException(
                entry.Kind != TicketEventKind.Note || entry.CustomerVisible
                    ? "Only internal notes can be deleted. What the customer can see is part of the record."
                    : entry.ActorUserId != userId
                        ? "Only the person who wrote a note can delete it."
                        : "A note can only be deleted in the first ten minutes after it was written.");
        }

        await db.TicketAttachments.Where(a => a.TicketEventId == entryId && a.TenantId == tenantId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.TicketEventId, (Guid?)null), ct);

        db.TicketEvents.Remove(entry);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Notes that a ticket is not to be counted as a deviation, with the reason §14.6
    /// requires — waiting time, force majeure, or one of the §14.7 exemptions.
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> ExcludeFromSlaAsync(
        Guid tenantId, Guid ticketId, string reason, string? actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
        if (ticket is null)
        {
            return null;
        }

        ticket.ExcludedFromSla = true;
        ticket.SlaExclusionReason = reason;
        ticket.UpdatedAt = at;

        db.TicketEvents.Add(Event(ticket.Id, TicketEventKind.Note, at, actor,
            $"Excluded from SLA measurement: {reason}", customerVisible: false));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <summary>
    /// Says who is working on a ticket, or clears it.
    ///
    /// <para>A claim rather than a dispatch: nobody is assigned work by the system. What
    /// this prevents is two people working the same fault without either knowing, which is
    /// the failure a queue without ownership actually produces — not idleness.</para>
    /// </summary>
    /// <param name="assignee">The person taking it, or null to put it back.</param>
    /// <param name="assigneeUserId">
    /// The account behind the name, when there is one. What makes the assignment something
    /// that can be written to, and what the round-robin counts from.
    /// </param>
    /// <param name="assigneeEmail">
    /// Where to tell them. Given, the assignment is announced — including when somebody
    /// takes a ticket themselves, because the mail is also the thing they reply to in order
    /// to answer the customer, and a person who claimed a ticket wants that as much as one
    /// who was handed it.
    /// </param>
    /// <param name="window">
    /// The support window, for the deadline in that mail. Resolved here when not supplied,
    /// so the common caller does not have to know it.
    /// </param>
    /// <param name="responseDue">§14.4's response target, likewise.</param>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> AssignAsync(
        Guid tenantId, Guid ticketId, string? assignee, string actor, DateTime at,
        string? assigneeUserId = null, string? assigneeEmail = null,
        SupportWindow? window = null, DateTime? responseDue = null,
        CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        string? previous = ticket.Assignee;
        string? next = string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim();

        if (previous == next && ticket.AssigneeUserId == assigneeUserId)
        {
            return ticket;
        }

        ticket.Assignee = next;
        ticket.AssigneeUserId = next is null ? null : assigneeUserId;

        // Not customer-visible: who at ENTIT is holding it is our business, and §14.1
        // promises the customer a named contact, not our rota.
        // Assigned, not Note: the notification sweep tells \"it is yours now\" from news by this kind.
        db.Set<TicketEvent>().Add(Event(
            ticket.Id, TicketEventKind.Assigned, at, actor,
            next is null
                ? $"Unassigned (was {previous})."
                : previous is null
                    ? $"Assigned to {next}."
                    : $"Reassigned from {previous} to {next}.",
            customerVisible: false));

        await db.SaveChangesAsync(ct);

        // After the save, and never fatal: an assignment that could not be announced is
        // still an assignment, and the technician will find it in the queue.
        if (next is not null && !string.IsNullOrWhiteSpace(assigneeEmail))
        {
            SupportWindow resolved = window ?? ticket.SupportWindow;

            await notifier.AnnounceAssignmentAsync(
                ticket, assigneeEmail, resolved,
                responseDue ?? TicketClock.Response(
                    ticket.ClockStartsAt, ticket.PriorityEffectiveFrom, ticket.Priority,
                    resolved, ticket.FirstResponseAt, at).Deadline,
                ct);
        }

        return ticket;
    }

    /// <summary>
    /// Records that §14.6's written incident report for a closed P1 has gone to the
    /// customer.
    ///
    /// <para>The deadline was computed and displayed from the beginning and there was no
    /// way to say it had been met — so the line stayed amber for ever and the obligation
    /// could not be discharged, only ignored. The report itself is a deliverable to the
    /// customer, so the event is theirs to see.</para>
    /// </summary>
    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> RecordIncidentReportAsync(
        Guid tenantId, Guid ticketId, string actor, DateTime at, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null || ticket.IncidentReportDeliveredAt is not null)
        {
            return ticket;
        }

        ticket.IncidentReportDeliveredAt = at;

        db.Set<TicketEvent>().Add(Event(
            ticket.Id, TicketEventKind.Note, at, actor,
            "§14.6 incident report delivered.",
            customerVisible: true));

        await db.SaveChangesAsync(ct);
        return ticket;
    }

    /// <param name="tenantId">
    /// Whose ticket. An input: a ticket carries customer correspondence, and
    /// <c>CustomerTicketsPanel</c> — a customer-facing portal panel — reaches these by id.
    /// </param>
    public async Task<Ticket?> GetAsync(Guid tenantId, Guid ticketId, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Tickets
            .Include(t => t.Events)
            .Include(t => t.Pauses)
            .Include(t => t.AffectedApps)
            .Include(t => t.Tags)
            .Include(t => t.Customer)
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);
    }

    /// <summary>What kind of mail is being written on a ticket.</summary>
    public enum MailKind
    {
        /// <summary>To the reporter and the §14.1 contacts.</summary>
        Reply,

        /// <summary>The same, with whoever else was on the customer's last mail in copy.</summary>
        ReplyAll,

        /// <summary>To somebody else entirely — a supplier, a colleague elsewhere. Internal on the history.</summary>
        Forward,
    }

    /// <summary>What sending a mail did.</summary>
    public readonly record struct MailOutcome(Ticket Ticket, IReadOnlyList<string> Reached);

    /// <summary>
    /// Sends a mail written on the ticket and puts it on the history — Zammad's reply, reply-all
    /// and forward.
    ///
    /// <para><b>Sanitised before anything else</b>, so what is mailed and what is stored are the
    /// same safe content (decision 3). The plain-text part is made from that same HTML.</para>
    ///
    /// <para>A reply is the customer hearing from a person, so like
    /// <see cref="ReplyToCustomerAsync"/> it discharges §14.4's response clock — and a reply that
    /// reached nobody is recorded as the failure it is, internal, with the clock left running.
    /// A forward goes to somebody who is not the customer: it is internal and is not a response.</para>
    /// </summary>
    /// <param name="extraRecipients">For a reply-all, who to copy; for a forward, who it goes to.</param>
    /// <exception cref="ArgumentException">Nothing to send, no one to send it to, or an address that is not one.</exception>
    public async Task<MailOutcome?> SendMailAsync(
        Guid tenantId, Guid ticketId, MailKind kind, string html, IReadOnlyList<string> extraRecipients,
        IReadOnlyList<OutboundAttachment> attachments, string? actor, DateTime at, CancellationToken ct = default)
    {
        string safe = RichText.Sanitize(html);
        string text = RichText.ToText(safe);

        if (text.Length == 0)
        {
            throw new ArgumentException("There is nothing to send.");
        }

        List<string> extra = [];
        foreach (string raw in extraRecipients.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            if (!MimeKit.MailboxAddress.TryParse(raw.Trim(), out MimeKit.MailboxAddress? parsed) || !parsed.Address.Contains('@'))
            {
                throw new ArgumentException($"\u201c{raw.Trim()}\u201d is not an e-mail address.");
            }

            if (!extra.Contains(parsed.Address, StringComparer.OrdinalIgnoreCase))
            {
                extra.Add(parsed.Address);
            }
        }

        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        List<string> to;
        List<string> cc = [];

        if (kind == MailKind.Forward)
        {
            if (extra.Count == 0)
            {
                throw new ArgumentException("Say who to forward it to.");
            }

            to = extra;
        }
        else
        {
            to = await notifier.DefaultRecipientsAsync(ticket, ct);

            if (kind == MailKind.ReplyAll)
            {
                cc = [.. extra.Where(e => !to.Contains(e, StringComparer.OrdinalIgnoreCase))];
            }

            if (to.Count == 0)
            {
                throw new ArgumentException("This ticket has no reporter address and no §14.1 contacts to reply to.");
            }
        }

        List<string> reached = await notifier.SendComposedAsync(
            ticket, new ComposedMail(to, cc, text, safe, attachments, kind == MailKind.Forward), ct);

        string files = attachments.Count == 0 ? "" : $"\n\nAttached: {string.Join(", ", attachments.Select(a => a.FileName))}.";

        if (reached.Count == 0)
        {
            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Note, at, actor,
                $"A mail could not be sent, so nobody has received it. What was written:\n\n{text}{files}",
                customerVisible: false, html: safe));

            await db.SaveChangesAsync(ct);
            return new MailOutcome(ticket, reached);
        }

        string who = string.Join(", ", to) + (cc.Count == 0 ? "" : $" (copy: {string.Join(", ", cc)})");

        db.TicketEvents.Add(Event(
            ticket.Id, TicketEventKind.Note, at, actor,
            kind == MailKind.Forward ? $"Forwarded to {who}:\n\n{text}{files}" : $"Replied to {who}:\n\n{text}{files}",
            customerVisible: kind != MailKind.Forward, html: safe));

        if (kind != MailKind.Forward && ticket.FirstResponseAt is null)
        {
            ticket.FirstResponseAt = at;
            ticket.Status = TicketStatus.InProgress;

            db.TicketEvents.Add(Event(
                ticket.Id, TicketEventKind.Responded, at, actor,
                "First response given by replying to the customer (§14.4)."));
        }

        ticket.UpdatedAt = at;

        await db.SaveChangesAsync(ct);
        return new MailOutcome(ticket, reached);
    }

    /// <summary>
    /// Who a reply-all would copy: everyone on the customer's last mail on this ticket — its
    /// sender and the addresses it was sent to — except our own support addresses and those a
    /// plain reply already reaches.
    /// </summary>
    public async Task<List<string>> ReplyAllCandidatesAsync(Guid tenantId, Guid ticketId, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return [];
        }

        InboundMailMessage? last = await db.InboundMailMessages.AsNoTracking()
            .Where(m => m.TicketId == ticketId && m.TenantId == tenantId)
            .OrderByDescending(m => m.ReceivedAt)
            .FirstOrDefaultAsync(ct);

        if (last is null)
        {
            return [];
        }

        HashSet<string> ours = new(StringComparer.OrdinalIgnoreCase);
        ours.UnionWith(await db.SupportMailboxes.AsNoTracking().Where(m => m.TenantId == tenantId).Select(m => m.Address).ToListAsync(ct));
        ours.UnionWith(await db.CustomerSupportAddresses.AsNoTracking().Where(a => a.CustomerId == ticket.CustomerId).Select(a => a.Address).ToListAsync(ct));
        ours.UnionWith(await notifier.DefaultRecipientsAsync(ticket, ct));

        List<string> candidates = [];

        foreach (string raw in new[] { last.FromAddress }.Concat((last.ToAddresses ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)))
        {
            if (MimeKit.MailboxAddress.TryParse(raw.Trim(), out MimeKit.MailboxAddress? a)
                && a.Address.Contains('@')
                && !ours.Contains(a.Address)
                && !candidates.Contains(a.Address, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(a.Address);
            }
        }

        return candidates;
    }

    /// <summary>What the ticket sidebar says about the customer and the reporter.</summary>
    /// <param name="OtherOpen">The customer's other open tickets, worst first, at most five.</param>
    /// <param name="ReporterTickets">How many tickets the same reporter address has raised.</param>
    public sealed record CustomerSummary(
        string Customer, int Open, int LastTwelveMonths, TimeSpan? OldestOpenAge,
        IReadOnlyList<(int Number, string Title, TicketPriority Priority)> OtherOpen, int ReporterTickets);

    /// <summary>
    /// Zammad's customer and organisation sidebars in one — here the customer IS the organisation —
    /// with the stats Zammad shows: tickets in the last twelve months, open now, oldest open.
    /// </summary>
    public async Task<CustomerSummary?> CustomerSummaryAsync(Guid tenantId, Guid ticketId, DateTime now, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Ticket? ticket = await db.Tickets.AsNoTracking().Include(t => t.Customer)
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.TenantId == tenantId, ct);

        if (ticket is null)
        {
            return null;
        }

        IQueryable<Ticket> theirs = db.Tickets.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.CustomerId == ticket.CustomerId);

        IQueryable<Ticket> open = theirs.Where(t =>
            t.Status != TicketStatus.Closed && t.Status != TicketStatus.Rejected && t.Status != TicketStatus.Merged);

        DateTime? oldest = await open.OrderBy(t => t.ReportedAt).Select(t => (DateTime?)t.ReportedAt).FirstOrDefaultAsync(ct);

        var others = await open.Where(t => t.Id != ticket.Id)
            .OrderBy(t => t.Priority).ThenBy(t => t.ReportedAt)
            .Take(5).Select(t => new { t.Number, t.Title, t.Priority }).ToListAsync(ct);

        string? email = ticket.RequestedByEmail?.Trim().ToLower();

        return new CustomerSummary(
            ticket.Customer.Name,
            await open.CountAsync(ct),
            await theirs.CountAsync(t => t.ReportedAt >= now.AddMonths(-12), ct),
            oldest is DateTime o ? now - o : null,
            [.. others.Select(x => (x.Number, x.Title, x.Priority))],
            email is null ? 0 : await theirs.CountAsync(t => t.RequestedByEmail != null && t.RequestedByEmail.ToLower() == email, ct));
    }

    /// <summary>The most tickets one search returns.</summary>
    public const int SearchLimit = 200;

    /// <summary>What a search found: the tickets, newest first, and whether there were more.</summary>
    public readonly record struct SearchResult(List<TicketSlaStatus> Tickets, bool Truncated);

    /// <summary>
    /// Searches a tenant's tickets — open and closed — with Zammad's syntax (<see cref="TicketSearch"/>).
    /// The tenant is applied before the query, so nothing a query says can reach another tenant's.
    /// </summary>
    /// <exception cref="TicketSearchException">The query could not be read, and why.</exception>
    public async Task<SearchResult> SearchAsync(Guid tenantId, string query, DateTime now, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new SearchResult([], false);
        }

        System.Linq.Expressions.Expression<Func<Ticket, bool>> condition =
            TicketSearch.Compile(TicketSearch.Parse(query), now);

        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<Ticket> found = await db.Tickets
            .Where(t => t.TenantId == tenantId)
            .Where(condition)
            .OrderByDescending(t => t.ReportedAt)
            .Take(SearchLimit + 1)
            .Include(t => t.Pauses)
            .Include(t => t.Events)
            .Include(t => t.Customer)
            .Include(t => t.Tags)
            .AsSplitQuery()
            .AsNoTracking()
            .ToListAsync(ct);

        bool truncated = found.Count > SearchLimit;

        return new SearchResult([.. found.Take(SearchLimit).Select(t => StatusOf(t, now))], truncated);
    }

    /// <summary>
    /// A ticket's id from its number, within one tenant — what a ticket's address carries. A
    /// number belonging to another tenant's ticket is no ticket here.
    /// </summary>
    public async Task<Guid?> FindByNumberAsync(Guid tenantId, int number, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Tickets.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.Number == number)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Where a ticket stands against every §14 clock.</summary>
    public static TicketSlaStatus StatusOf(Ticket ticket, DateTime now)
    {
        IReadOnlyList<ClockPause> pauses =
            [.. ticket.Pauses.Select(p => new ClockPause(p.StartedAt, p.EndedAt))];

        ClockStatus response = TicketClock.Response(
            ticket.ClockStartsAt, ticket.PriorityEffectiveFrom, ticket.Priority,
            ticket.SupportWindow, ticket.FirstResponseAt, now);

        ClockStatus resolution = TicketClock.Resolution(
            ticket.ClockStartsAt, ticket.PriorityEffectiveFrom, ticket.Priority,
            ticket.SupportWindow, pauses, ticket.ResolvedAt, now);

        DateTime? escalation = TicketClock.EscalationDue(
            ticket.ClockStartsAt, ticket.PriorityEffectiveFrom, ticket.Priority,
            ticket.SupportWindow, pauses, ticket.ResolvedAt);

        DateTime? reportDue =
            ticket.Priority == TicketPriority.P1 && ticket.ClosedAt is not null
                ? BusinessCalendar.WorkingDaysDeadline(
                    ticket.ClosedAt.Value, TicketSla.IncidentReportWorkingDays)
                : null;

        // The last thing the customer was actually told. Registration counts as the start
        // of the silence: from their side, reporting a fault and hearing nothing is the
        // case §14.4 exists for.
        DateTime lastUpdate = ticket.Events
            .Where(e => e.CustomerVisible)
            .Select(e => e.At)
            .DefaultIfEmpty(ticket.ClockStartsAt)
            .Max();

        DateTime? updateDue = TicketClock.UpdateDue(
            lastUpdate, ticket.Priority, ticket.SupportWindow, pauses,
            ticket.ResolvedAt ?? ticket.ClosedAt);

        return new TicketSlaStatus(
            ticket, response, resolution, escalation, reportDue, updateDue, lastUpdate);
    }

    /// <summary>
    /// The open queue for a customer, worst first, each with its clocks evaluated.
    /// </summary>
    /// <param name="tenantId">
    /// Whose customer. A customer belongs to one tenant, so this is the row predicate the
    /// customer id on its own was standing in for.
    /// </param>
    public async Task<List<TicketSlaStatus>> GetOpenQueueAsync(
        Guid tenantId, Guid customerId, DateTime now, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<Ticket> open = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .AsNoTracking()
            .Where(t => t.CustomerId == customerId && t.TenantId == tenantId
                        && t.Status != TicketStatus.Closed
                        && t.Status != TicketStatus.Rejected
                        && t.Status != TicketStatus.Merged)
            .OrderBy(t => t.Priority)
            .ThenBy(t => t.ReportedAt)
            .ToListAsync(ct);

        return [.. open.Select(t => StatusOf(t, now))];
    }

    /// <summary>
    /// Every open ticket for a tenant, worst first, whichever customer reported it.
    ///
    /// <para>The queue an operator actually works from. Per customer, the same question needed one
    /// drill-in per customer and gave no way to see which ticket across all of them runs out first —
    /// which is the only ordering that matters when one person is answering all of them.</para>
    ///
    /// <para>The customer comes back with each row, because a queue spanning customers has to say whose
    /// ticket each one is, and asking per row would be a query per ticket.</para>
    /// </summary>
    public async Task<List<TicketSlaStatus>> GetTenantQueueAsync(
        Guid tenantId, DateTime now, CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<Ticket> open = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .Include(t => t.Customer)
            .Include(t => t.Tags)
            .AsNoTracking()
            .Where(t => t.TenantId == tenantId
                        && t.Status != TicketStatus.Closed
                        && t.Status != TicketStatus.Rejected
                        && t.Status != TicketStatus.Merged)
            .OrderBy(t => t.Priority)
            .ThenBy(t => t.ReportedAt)
            .ToListAsync(ct);

        return [.. open.Select(t => StatusOf(t, now))];
    }

    /// <summary>
    /// Tickets reported in a period, for the monthly report of §16.1 and the SLA figures of
    /// §14.6.
    /// </summary>
    public async Task<List<TicketSlaStatus>> GetForPeriodAsync(
        Guid tenantId, Guid customerId, DateTime from, DateTime to, DateTime now,
        CancellationToken ct = default)
    {
        using SupportDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<Ticket> tickets = await db.Tickets
            .Include(t => t.Pauses)
            // §14.4's update clock reads the customer-visible events; without them
            // every ticket looks as though nobody has said anything since it arrived.
            .Include(t => t.Events)
            .AsNoTracking()
            .Where(t => t.CustomerId == customerId && t.TenantId == tenantId
                     && t.ReportedAt >= from && t.ReportedAt < to)
            .OrderBy(t => t.ReportedAt)
            .ToListAsync(ct);

        return [.. tickets.Select(t => StatusOf(t, now))];
    }

    /// <summary>
    /// What an application is covered by: the §9 support window, whether that was actually
    /// found, and whether §4.1's guaranteed response applies yet.
    ///
    /// <para>Shared by opening a ticket and moving one, because a move to another
    /// application changes every one of them. Two copies of this would mean a moved ticket
    /// measured against the window of the agreement it left.</para>
    /// </summary>
    /// <param name="appId">The application, or null where none is known.</param>
    /// <param name="at">The moment the cover is asked about — a ticket's reporting time.</param>
    private async Task<(SupportWindow Window, bool WindowKnown, bool SlaApplied)>
        ResolveCoverAsync(Guid tenantId, Guid? appId, DateTime at, CancellationToken ct)
    {
        SupportWindow window = SupportWindow.S1;
        bool windowKnown = false;

        // §4.1 and §8: until the start protocol is signed, tickets are handled on a
        // best-effort basis with no guaranteed response. Assumed true for a ticket with no
        // application, which is where the agreement's terms cannot be looked up at all —
        // holding ourselves to them is the safe direction to be wrong in.
        bool slaApplied = true;

        if (appId is not null)
        {
            ResolvedServiceLevel? level = await contracts.ResolveServiceLevelAsync(tenantId, appId.Value, at, ct);

            if (level is not null)
            {
                slaApplied = level.Value.SlaApplies;
            }

            if (level?.Window is not null)
            {
                window = level.Value.Window.Value;
                windowKnown = true;
            }
        }

        return (window, windowKnown, slaApplied);
    }

    /// <summary>
    /// The next ticket number. Read from the table rather than from a database sequence,
    /// because all three providers spell those differently; the unique index on
    /// (tenant, number) is what actually guarantees no two tickets share one.
    ///
    /// <para><b>Allocated across the whole installation, not per tenant</b>, although the
    /// index is per tenant. The number is the only thing in the Message-Id we stamp on our
    /// own mail — <c>ticket-1042.…@entkube</c> — so it is what a reply is threaded by, and
    /// it is what the receipt instructs the customer to keep in the subject for as long as
    /// the ticket is open. A ticket can now be moved to another tenant, and both of those
    /// promises have to survive the move: a number that meant a different ticket on the
    /// other side could not be kept, and renumbering would strand every reply quoting the
    /// old one. Tenants therefore see gaps in their sequence, which costs nothing, rather
    /// than sharing numbers, which would cost the reference its meaning.</para>
    /// </summary>
    private static async Task<int> NextNumberAsync(
        SupportDbContext db, CancellationToken ct)
    {
        int highest = await db.Tickets
            .Select(t => (int?)t.Number)
            .MaxAsync(ct) ?? 0;

        return highest + 1;
    }

    private static TicketEvent Event(
        Guid ticketId, TicketEventKind kind, DateTime at, string? actor, string detail,
        bool customerVisible = true, string? html = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            TicketId = ticketId,
            Kind = kind,
            At = at,
            Actor = actor,
            Detail = detail,
            CustomerVisible = customerVisible,
            DetailHtml = html,
        };

    private static string Describe(WaitingOn waitingOn) => waitingOn switch
    {
        WaitingOn.Customer => "the customer",
        WaitingOn.CustomerVendor => "the customer's supplier",
        WaitingOn.ThirdParty => "a third party",
        _ => "another party",
    };
}
