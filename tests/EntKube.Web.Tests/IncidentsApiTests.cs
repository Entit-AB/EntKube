using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's incidents, maintenance windows and Alertmanager silences through the API, so an
/// agent on call can do what an operator does on the Incidents page and the Alerts tab: read one
/// incident with its notes and where it was sent, see the open incidents grouped by cause, read the
/// alerting figures, acknowledge, resolve, assign, annotate and re-send an incident, schedule and
/// end a maintenance window, and read, add and end silences on a cluster.
///
/// <para>The story: one tenant runs a production cluster with kube-prometheus-stack, and a lab
/// cluster with nothing to ask. On production, "ApiDown" is firing on two pods (two active
/// incidents), "DiskFilling" has been acknowledged by somebody, and "OldOutage" was resolved
/// yesterday. ApiDown has a note, and two deliveries to the tenant's Slack channel: one that went
/// through, and one whose error repeats the channel's webhook address. The channel is switched
/// off, so re-sending reaches nobody. The tenant has one maintenance window on production. A
/// second tenant has a cluster, a firing incident and a maintenance window, which every route here
/// must treat as though they do not exist.</para>
///
/// <para>No cluster has a kubeconfig, so whatever reaches Alertmanager ends with EntKube saying it
/// has no way in: that is how the tests know a request got past the API's own checks.</para>
///
/// <para>The page's levels: reading an incident is <c>incidents:read</c> (Incidents: View), acting on
/// one <c>incidents:write</c> (Incidents: Edit); maintenance windows and silences are
/// <c>alerts:read</c> and <c>alerts:write</c> (Alerting: View and Edit); the figures are the
/// analytics tab's, <c>ops:read</c> (Monitoring: View).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class IncidentsApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid prometheusId = Guid.NewGuid();
    private readonly Guid apiDownOneId = Guid.NewGuid();
    private readonly Guid apiDownTwoId = Guid.NewGuid();
    private readonly Guid diskFillingId = Guid.NewGuid();
    private readonly Guid oldOutageId = Guid.NewGuid();
    private readonly Guid slackId = Guid.NewGuid();
    private readonly Guid windowId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerIncidentId = Guid.NewGuid();
    private readonly Guid strangerWindowId = Guid.NewGuid();

    public IncidentsApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    /// <summary>The Slack channel's webhook, its secret path and its signing secret. No answer may ever carry any of them.</summary>
    private string WebhookToken => $"XoXoSeCrEt{suffix}";

    private string WebhookUrl => $"https://hooks.slack.example.invalid/services/T0/B0/{WebhookToken}";

    private string SigningSecret => $"signing-{suffix}-0123456789";

    /// <summary>What the API records as having acted, for a token holding only <paramref name="scope"/>.</summary>
    private static string ActorFor(string scope) => $"api-token:doc-test {scope}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"instranger-{suffix}", Slug = $"instranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = environmentId, TenantId = fixture.TokenTenantId, Name = $"inprod-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"intheirs-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionId, TenantId = fixture.TokenTenantId, EnvironmentId = environmentId,
                Name = $"in-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labId, TenantId = fixture.TokenTenantId, EnvironmentId = environmentId,
                Name = $"in-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"in-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.SaveChanges();

        // Production runs kube-prometheus-stack, so it has an Alertmanager to ask; the lab does not.
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = prometheusId, ClusterId = productionId, Name = "kube-prometheus-stack", ComponentType = "HelmChart",
            HelmChartName = "kube-prometheus-stack", Status = ComponentStatus.Installed, Namespace = "monitoring",
            InstalledAt = DateTime.UtcNow.AddDays(-30),
        });

        DateTime now = DateTime.UtcNow;

        db.AlertIncidents.AddRange(
            new AlertIncident
            {
                Id = apiDownOneId, ClusterId = productionId, Fingerprint = $"fp1-{suffix}", AlertName = $"ApiDown{suffix}",
                Severity = "critical", Summary = "The API is not answering", Description = "Pod api-0 fails its probe",
                RunbookUrl = "https://runbooks.example.com/api-down", LabelsJson = """{"namespace":"shop","pod":"api-0"}""",
                StartsAt = now.AddMinutes(-30), Status = IncidentStatus.Active,
            },
            new AlertIncident
            {
                Id = apiDownTwoId, ClusterId = productionId, Fingerprint = $"fp2-{suffix}", AlertName = $"ApiDown{suffix}",
                Severity = "critical", Summary = "The API is not answering", LabelsJson = """{"namespace":"shop","pod":"api-1"}""",
                StartsAt = now.AddMinutes(-25), Status = IncidentStatus.Active,
            },
            new AlertIncident
            {
                Id = diskFillingId, ClusterId = productionId, Fingerprint = $"fp3-{suffix}", AlertName = $"DiskFilling{suffix}",
                Severity = "warning", Summary = "A volume is 90% full", StartsAt = now.AddHours(-2),
                Status = IncidentStatus.Acknowledged, AcknowledgedBy = "maria", AcknowledgedAt = now.AddHours(-1),
            },
            new AlertIncident
            {
                Id = oldOutageId, ClusterId = productionId, Fingerprint = $"fp4-{suffix}", AlertName = $"OldOutage{suffix}",
                Severity = "critical", Summary = "Yesterday's outage", StartsAt = now.AddDays(-1),
                Status = IncidentStatus.Resolved, ResolvedAt = now.AddDays(-1).AddHours(1), EndsAt = now.AddDays(-1).AddHours(1),
            },
            new AlertIncident
            {
                Id = strangerIncidentId, ClusterId = strangerClusterId, Fingerprint = $"fp5-{suffix}", AlertName = $"TheirAlert{suffix}",
                Severity = "critical", Summary = "Their secret outage", StartsAt = now.AddMinutes(-10), Status = IncidentStatus.Active,
            });

        // Switched off, so re-sending an incident reaches nobody from this suite.
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = slackId, TenantId = fixture.TokenTenantId, Name = $"on-call-slack-{suffix}", Type = NotificationChannelType.Slack,
            ConfigurationJson = JsonSerializer.Serialize(new { webhookUrl = WebhookUrl, signingSecret = SigningSecret }),
            IsEnabled = false,
        });

        db.MaintenanceWindows.AddRange(
            new MaintenanceWindow
            {
                Id = windowId, TenantId = fixture.TokenTenantId, ClusterId = productionId, Title = $"Node upgrades {suffix}",
                StartsAt = now.AddDays(2), EndsAt = now.AddDays(2).AddHours(2), CreatedBy = "maria",
            },
            new MaintenanceWindow
            {
                Id = strangerWindowId, TenantId = strangerTenantId, ClusterId = strangerClusterId, Title = $"Their window {suffix}",
                StartsAt = now.AddDays(1), EndsAt = now.AddDays(1).AddHours(1), CreatedBy = "them",
            });
        db.SaveChanges();

        db.IncidentNotes.Add(new IncidentNote
        {
            IncidentId = apiDownOneId, Author = "maria", Content = "Looking at the probe", CreatedAt = now.AddMinutes(-20),
        });
        db.NotificationDeliveries.AddRange(
            new NotificationDelivery
            {
                IncidentId = apiDownOneId, ChannelId = slackId, IsFiring = true, Success = true, SentAt = now.AddMinutes(-29),
            },
            new NotificationDelivery
            {
                IncidentId = apiDownOneId, ChannelId = slackId, IsFiring = true, Success = false, SentAt = now.AddMinutes(-28),
                Error = $"POST {WebhookUrl} answered 403 (signature {SigningSecret} rejected)",
            });
        db.SaveChanges();
    }

    public void Dispose()
    {
        Guid[] clusters = [productionId, labId, strangerClusterId];

        using ApplicationDbContext db = Db();
        List<Guid> incidents = [.. db.AlertIncidents.Where(i => clusters.Contains(i.ClusterId)).Select(i => i.Id)];

        db.NotificationDeliveries.RemoveRange(db.NotificationDeliveries.Where(d => incidents.Contains(d.IncidentId) || d.ChannelId == slackId));
        db.IncidentNotes.RemoveRange(db.IncidentNotes.Where(n => incidents.Contains(n.IncidentId)));
        db.SaveChanges();
        db.AlertIncidents.RemoveRange(db.AlertIncidents.Where(i => incidents.Contains(i.Id)));
        db.NotificationChannels.RemoveRange(db.NotificationChannels.Where(c => c.Id == slackId));
        db.MaintenanceWindows.RemoveRange(db.MaintenanceWindows.Where(
            w => (w.ClusterId != null && clusters.Contains(w.ClusterId.Value)) || w.Title.EndsWith(suffix)));
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => clusters.Contains(c.ClusterId)));
        db.SaveChanges();
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => clusters.Contains(c.Id)));
        db.SaveChanges();
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == environmentId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 || body[0] is not ('{' or '[') ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private AlertIncident Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.AlertIncidents.AsNoTracking().Include(i => i.Notes).Single(i => i.Id == id);
    }

    private MaintenanceWindow? StoredWindow(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.MaintenanceWindows.AsNoTracking().SingleOrDefault(w => w.Id == id);
    }

    private int WindowsTitled(string title)
    {
        using ApplicationDbContext db = Db();
        return db.MaintenanceWindows.Count(w => w.Title == title);
    }

    /// <summary>Every property name anywhere in an answer, so one called "configurationJson" cannot hide in a nested object.</summary>
    private static IEnumerable<string> PropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                yield return property.Name;

                foreach (string inner in PropertyNames(property.Value))
                {
                    yield return inner;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                foreach (string inner in PropertyNames(item))
                {
                    yield return inner;
                }
            }
        }
    }

    private static string Ids(params Guid[] ids) => JsonSerializer.Serialize(new { ids });

    private string WindowBody(
        string? title = null, Guid? clusterId = null, DateTime? startsAt = null, DateTime? endsAt = null,
        string? kind = "Planned", DateTime? announcedAt = null)
    {
        DateTime start = startsAt ?? DateTime.UtcNow.AddDays(5);

        return JsonSerializer.Serialize(new
        {
            title = title ?? $"Database failover drill {suffix}",
            description = "Primary moves to the other zone",
            clusterId = clusterId ?? productionId,
            startsAt = start,
            endsAt = endsAt ?? start.AddHours(1),
            kind,
            announcedAt,
        });
    }

    private static string SilenceBody(object? matchers = null, int? durationHours = 2, string? comment = "Deploying a fix") =>
        JsonSerializer.Serialize(new
        {
            matchers = matchers ?? new[] { new { name = "alertname", value = "ApiDown" } },
            durationHours,
            comment,
        });

    // ── Reading an incident ──

    [Fact]
    public async Task GetIncident_ShowsTheIncidentWithItsNotesAndWhereItWasSent_AndNotAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/incidents/{apiDownOneId}", ApiScopes.IncidentsRead);
        (HttpStatusCode theirs, _, string theirsRaw) =
            await CallAsync("GET", $"/api/v1/incidents/{strangerIncidentId}", ApiScopes.IncidentsRead);
        (HttpStatusCode missing, _, _) =
            await CallAsync("GET", $"/api/v1/incidents/{Guid.NewGuid()}", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("id").GetGuid().Should().Be(apiDownOneId);
        body.GetProperty("alertName").GetString().Should().Be($"ApiDown{suffix}");
        body.GetProperty("status").GetString().Should().Be("Active");
        body.GetProperty("clusterId").GetGuid().Should().Be(productionId);
        body.GetProperty("clusterName").GetString().Should().Be($"in-production-{suffix}");
        body.GetProperty("description").GetString().Should().Be("Pod api-0 fails its probe");
        body.GetProperty("labels").GetProperty("pod").GetString().Should().Be("api-0");

        JsonElement note = body.GetProperty("notes").EnumerateArray().Should().ContainSingle().Subject;
        note.GetProperty("author").GetString().Should().Be("maria");
        note.GetProperty("content").GetString().Should().Be("Looking at the probe");

        JsonElement[] deliveries = [.. body.GetProperty("deliveries").EnumerateArray()];
        deliveries.Should().HaveCount(2);
        deliveries.Should().OnlyContain(d => d.GetProperty("channel").GetString() == $"on-call-slack-{suffix}");
        deliveries.Should().OnlyContain(d => d.GetProperty("channelType").GetString() == "Slack");
        deliveries.Select(d => d.GetProperty("success").GetBoolean()).Should().BeEquivalentTo([true, false]);

        theirs.Should().Be(HttpStatusCode.NotFound);
        theirsRaw.Should().NotContain("Their secret outage");
        missing.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A delivery is answered as the channel's name and type, whether it went through, and its error —
    /// never the channel's configuration, which holds its webhook address, tokens and signing secret.
    /// And when the error itself repeats the address or the secret, as an HTTP failure can, those are
    /// taken out of it before it is answered.
    /// </summary>
    [Fact]
    public async Task GetIncident_NeverCarriesAChannelsWebhookOrSecret_NotEvenInsideAnError()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/incidents/{apiDownOneId}", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain(WebhookToken).And.NotContain(SigningSecret).And.NotContain("hooks.slack.example.invalid/services");
        PropertyNames(body).Should().NotContain(n => n.Contains("configuration", StringComparison.OrdinalIgnoreCase)
            || n.Contains("webhook", StringComparison.OrdinalIgnoreCase)
            || n.Contains("secret", StringComparison.OrdinalIgnoreCase));

        JsonElement failed = body.GetProperty("deliveries").EnumerateArray().Single(d => !d.GetProperty("success").GetBoolean());
        failed.GetProperty("error").GetString().Should().Contain("answered 403", "the rest of the error still says what went wrong");
    }

    [Fact]
    public async Task ListIncidentGroups_GroupsTheTenantsOpenIncidentsByCause_AndNoStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/incidents/groups", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement[] groups = [.. body.GetProperty("groups").EnumerateArray()];

        JsonElement apiDown = groups.Single(g => g.GetProperty("alertName").GetString() == $"ApiDown{suffix}");
        apiDown.GetProperty("count").GetInt32().Should().Be(2);
        apiDown.GetProperty("incidentIds").EnumerateArray().Select(i => i.GetGuid()).Should().BeEquivalentTo([apiDownOneId, apiDownTwoId]);
        apiDown.GetProperty("clusterId").GetGuid().Should().Be(productionId);
        apiDown.GetProperty("namespaces").EnumerateArray().Select(n => n.GetString()).Should().Equal("shop");

        groups.Should().Contain(g => g.GetProperty("alertName").GetString() == $"DiskFilling{suffix}"
            && g.GetProperty("anyAcknowledged").GetBoolean());
        groups.Should().NotContain(g => g.GetProperty("alertName").GetString() == $"OldOutage{suffix}", "it is resolved");
        raw.Should().NotContain($"TheirAlert{suffix}");
    }

    [Fact]
    public async Task GetIncidentStats_IsTheAnalyticsTabsFigures_OverTheWindowAsked()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/incidents/stats?windowDays=7", ApiScopes.OpsRead);
        (HttpStatusCode tooLong, _, string tooLongRaw) =
            await CallAsync("GET", "/api/v1/incidents/stats?windowDays=400", ApiScopes.OpsRead);
        (HttpStatusCode none, _, _) =
            await CallAsync("GET", "/api/v1/incidents/stats?windowDays=0", ApiScopes.OpsRead);
        (HttpStatusCode incidentsOnly, _, _) =
            await CallAsync("GET", "/api/v1/incidents/stats", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("windowDays").GetInt32().Should().Be(7);
        body.GetProperty("active").GetInt32().Should().BeGreaterThanOrEqualTo(2);
        body.GetProperty("acknowledged").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        body.GetProperty("topAlerts").EnumerateArray()
            .Should().Contain(a => a.GetProperty("name").GetString() == $"ApiDown{suffix}" && a.GetProperty("count").GetInt32() == 2);
        body.GetProperty("byCluster").EnumerateArray()
            .Should().Contain(c => c.GetProperty("name").GetString() == $"in-production-{suffix}" && c.GetProperty("count").GetInt32() == 4);
        raw.Should().NotContain($"TheirAlert{suffix}").And.NotContain($"in-theirs-{suffix}");

        tooLong.Should().Be(HttpStatusCode.BadRequest, tooLongRaw);
        none.Should().Be(HttpStatusCode.BadRequest);
        incidentsOnly.Should().Be(HttpStatusCode.Forbidden, "the figures are the analytics tab's, at Monitoring: View");
    }

    // ── Acting on one incident ──

    [Fact]
    public async Task AcknowledgeIncident_RecordsTheToken_AndRefusesOneThatIsNotFiring_AndNotAStrangers()
    {
        (HttpStatusCode readOnly, _, _) =
            await CallAsync("POST", $"/api/v1/incidents/{apiDownOneId}/acknowledge", ApiScopes.IncidentsRead);
        (HttpStatusCode acknowledged, _, string raw) =
            await CallAsync("POST", $"/api/v1/incidents/{apiDownOneId}/acknowledge", ApiScopes.IncidentsWrite);
        (HttpStatusCode again, _, string againRaw) =
            await CallAsync("POST", $"/api/v1/incidents/{apiDownOneId}/acknowledge", ApiScopes.IncidentsWrite);
        (HttpStatusCode resolved, _, string resolvedRaw) =
            await CallAsync("POST", $"/api/v1/incidents/{oldOutageId}/acknowledge", ApiScopes.IncidentsWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/incidents/{strangerIncidentId}/acknowledge", ApiScopes.IncidentsWrite);

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        acknowledged.Should().Be(HttpStatusCode.NoContent, raw);
        AlertIncident stored = Stored(apiDownOneId);
        stored.Status.Should().Be(IncidentStatus.Acknowledged);
        stored.AcknowledgedBy.Should().Be(ActorFor(ApiScopes.IncidentsWrite));

        again.Should().Be(HttpStatusCode.Conflict, "acknowledging what is already acknowledged would do nothing");
        againRaw.Should().Contain("Acknowledged");
        resolved.Should().Be(HttpStatusCode.Conflict, resolvedRaw);
        resolvedRaw.Should().Contain("Resolved");
        Stored(oldOutageId).Status.Should().Be(IncidentStatus.Resolved);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerIncidentId).Status.Should().Be(IncidentStatus.Active);
    }

    [Fact]
    public async Task ResolveIncident_ResolvesAnOpenOne_AndRefusesOneAlreadyResolved_AndNotAStrangers()
    {
        (HttpStatusCode acknowledgedOne, _, string raw) =
            await CallAsync("POST", $"/api/v1/incidents/{diskFillingId}/resolve", ApiScopes.IncidentsWrite);
        (HttpStatusCode again, _, string againRaw) =
            await CallAsync("POST", $"/api/v1/incidents/{diskFillingId}/resolve", ApiScopes.IncidentsWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/incidents/{strangerIncidentId}/resolve", ApiScopes.IncidentsWrite);

        acknowledgedOne.Should().Be(HttpStatusCode.NoContent, raw);
        AlertIncident stored = Stored(diskFillingId);
        stored.Status.Should().Be(IncidentStatus.Resolved);
        stored.ResolvedAt.Should().NotBeNull();

        again.Should().Be(HttpStatusCode.Conflict, againRaw);
        againRaw.Should().Contain("already resolved");
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerIncidentId).Status.Should().Be(IncidentStatus.Active);
    }

    [Fact]
    public async Task AssignIncident_RecordsTheAssignee_AsThePageWouldTakeIt()
    {
        (HttpStatusCode assigned, _, string raw) = await CallAsync(
            "PUT", $"/api/v1/incidents/{apiDownTwoId}/assignee", ApiScopes.IncidentsWrite, """{"assignee":"  erik@example.com "}""");
        (HttpStatusCode blank, _, _) = await CallAsync(
            "PUT", $"/api/v1/incidents/{apiDownTwoId}/assignee", ApiScopes.IncidentsWrite, """{"assignee":"   "}""");
        (HttpStatusCode tooLong, _, _) = await CallAsync(
            "PUT", $"/api/v1/incidents/{apiDownTwoId}/assignee", ApiScopes.IncidentsWrite,
            JsonSerializer.Serialize(new { assignee = new string('a', 201) }));
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "PUT", $"/api/v1/incidents/{strangerIncidentId}/assignee", ApiScopes.IncidentsWrite, """{"assignee":"erik"}""");

        assigned.Should().Be(HttpStatusCode.NoContent, raw);
        AlertIncident stored = Stored(apiDownTwoId);
        stored.AssignedTo.Should().Be("erik@example.com");
        stored.AssignedAt.Should().NotBeNull();

        blank.Should().Be(HttpStatusCode.BadRequest);
        tooLong.Should().Be(HttpStatusCode.BadRequest);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerIncidentId).AssignedTo.Should().BeNull();
    }

    [Fact]
    public async Task AddIncidentNote_WritesItUnderTheTokensName_AndRefusesAnEmptyOrOverlongOne()
    {
        (HttpStatusCode added, _, string raw) = await CallAsync(
            "POST", $"/api/v1/incidents/{apiDownTwoId}/notes", ApiScopes.IncidentsWrite, """{"content":" Rolled back to 4.2.1 "}""");
        (HttpStatusCode empty, _, _) = await CallAsync(
            "POST", $"/api/v1/incidents/{apiDownTwoId}/notes", ApiScopes.IncidentsWrite, """{"content":""}""");
        (HttpStatusCode tooLong, _, _) = await CallAsync(
            "POST", $"/api/v1/incidents/{apiDownTwoId}/notes", ApiScopes.IncidentsWrite,
            JsonSerializer.Serialize(new { content = new string('n', 2001) }));
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/incidents/{strangerIncidentId}/notes", ApiScopes.IncidentsWrite, """{"content":"hello"}""");

        added.Should().Be(HttpStatusCode.NoContent, raw);
        IncidentNote note = Stored(apiDownTwoId).Notes.Should().ContainSingle().Subject;
        note.Content.Should().Be("Rolled back to 4.2.1");
        note.Author.Should().Be(ActorFor(ApiScopes.IncidentsWrite));

        empty.Should().Be(HttpStatusCode.BadRequest);
        tooLong.Should().Be(HttpStatusCode.BadRequest);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerIncidentId).Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task ReNotifyIncident_AnswersHowManyChannelsWereSentTo_AndNotAStrangers()
    {
        (HttpStatusCode sent, JsonElement body, string raw) =
            await CallAsync("POST", $"/api/v1/incidents/{apiDownOneId}/renotify", ApiScopes.IncidentsWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/incidents/{strangerIncidentId}/renotify", ApiScopes.IncidentsWrite);
        (HttpStatusCode readOnly, _, _) =
            await CallAsync("POST", $"/api/v1/incidents/{apiDownOneId}/renotify", ApiScopes.IncidentsRead);

        sent.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("channelsNotified").GetInt32().Should().Be(0, "the tenant's only channel is switched off");
        theirs.Should().Be(HttpStatusCode.NotFound);
        readOnly.Should().Be(HttpStatusCode.Forbidden);
    }

    // ── Acting on many ──

    /// <summary>
    /// A list naming any incident that is not the tenant's is refused whole, and nothing is done:
    /// an agent that got one id wrong should find out, not have the rest acted on behind its back.
    /// The refusal names none of the ids, so it cannot be used to learn which exist.
    /// </summary>
    [Fact]
    public async Task AcknowledgeIncidents_RefusesTheWholeListWhenOneIsNotTheTenants_AndOtherwiseSaysWhatChanged()
    {
        (HttpStatusCode mixed, _, string mixedRaw) = await CallAsync(
            "POST", "/api/v1/incidents/acknowledge", ApiScopes.IncidentsWrite, Ids(apiDownOneId, strangerIncidentId));
        AlertIncident untouched = Stored(apiDownOneId);

        (HttpStatusCode empty, _, _) = await CallAsync(
            "POST", "/api/v1/incidents/acknowledge", ApiScopes.IncidentsWrite, Ids());
        (HttpStatusCode done, JsonElement body, string raw) = await CallAsync(
            "POST", "/api/v1/incidents/acknowledge", ApiScopes.IncidentsWrite, Ids(apiDownOneId, apiDownTwoId, diskFillingId, apiDownOneId));

        mixed.Should().Be(HttpStatusCode.NotFound);
        mixedRaw.Should().NotContain(strangerIncidentId.ToString());
        untouched.Status.Should().Be(IncidentStatus.Active, "nothing in a refused list is acted on");
        Stored(strangerIncidentId).Status.Should().Be(IncidentStatus.Active);

        empty.Should().Be(HttpStatusCode.BadRequest);

        done.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("changed").EnumerateArray().Select(i => i.GetGuid()).Should().BeEquivalentTo([apiDownOneId, apiDownTwoId]);
        body.GetProperty("unchanged").EnumerateArray().Select(i => i.GetGuid()).Should().BeEquivalentTo([diskFillingId]);
        Stored(apiDownTwoId).AcknowledgedBy.Should().Be(ActorFor(ApiScopes.IncidentsWrite));
        Stored(diskFillingId).AcknowledgedBy.Should().Be("maria", "it was acknowledged already, and by somebody else");
    }

    [Fact]
    public async Task ResolveIncidents_RefusesTheWholeListWhenOneIsNotTheTenants_AndOtherwiseSaysWhatChanged()
    {
        (HttpStatusCode mixed, _, _) = await CallAsync(
            "POST", "/api/v1/incidents/resolve", ApiScopes.IncidentsWrite, Ids(apiDownTwoId, strangerIncidentId));
        IncidentStatus untouched = Stored(apiDownTwoId).Status;

        (HttpStatusCode tooMany, _, _) = await CallAsync(
            "POST", "/api/v1/incidents/resolve", ApiScopes.IncidentsWrite,
            Ids([.. Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid())]));
        (HttpStatusCode done, JsonElement body, string raw) = await CallAsync(
            "POST", "/api/v1/incidents/resolve", ApiScopes.IncidentsWrite, Ids(apiDownTwoId, oldOutageId));

        mixed.Should().Be(HttpStatusCode.NotFound);
        untouched.Should().Be(IncidentStatus.Active);
        Stored(strangerIncidentId).Status.Should().Be(IncidentStatus.Active);
        tooMany.Should().Be(HttpStatusCode.BadRequest);

        done.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("changed").EnumerateArray().Select(i => i.GetGuid()).Should().Equal(apiDownTwoId);
        body.GetProperty("unchanged").EnumerateArray().Select(i => i.GetGuid()).Should().Equal(oldOutageId);
        Stored(apiDownTwoId).Status.Should().Be(IncidentStatus.Resolved);
    }

    // ── Maintenance windows ──

    [Fact]
    public async Task ListMaintenanceWindows_ShowsTheTenantsWindows_AndNoStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/maintenance-windows", ApiScopes.AlertsRead);
        (HttpStatusCode incidentsOnly, _, _) =
            await CallAsync("GET", "/api/v1/maintenance-windows", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement window = body.GetProperty("windows").EnumerateArray().Single(w => w.GetProperty("id").GetGuid() == windowId);
        window.GetProperty("title").GetString().Should().Be($"Node upgrades {suffix}");
        window.GetProperty("clusterId").GetGuid().Should().Be(productionId);
        window.GetProperty("clusterName").GetString().Should().Be($"in-production-{suffix}");
        window.GetProperty("kind").GetString().Should().Be("Planned");
        raw.Should().NotContain($"Their window {suffix}");
        incidentsOnly.Should().Be(HttpStatusCode.Forbidden, "maintenance windows are on the Alerting tab");
    }

    [Fact]
    public async Task CreateMaintenanceWindow_RecordsTheTokenAndAnswersTheWindow()
    {
        (HttpStatusCode created, JsonElement body, string raw) =
            await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite, WindowBody(kind: "Emergency"));

        created.Should().Be(HttpStatusCode.OK, raw);
        Guid id = body.GetProperty("id").GetGuid();
        body.GetProperty("title").GetString().Should().Be($"Database failover drill {suffix}");
        body.GetProperty("kind").GetString().Should().Be("Emergency");
        body.GetProperty("createdBy").GetString().Should().Be(ActorFor(ApiScopes.AlertsWrite));

        MaintenanceWindow stored = StoredWindow(id)!;
        stored.TenantId.Should().Be(fixture.TokenTenantId);
        stored.ClusterId.Should().Be(productionId);
        stored.Kind.Should().Be(MaintenanceKind.Emergency);
    }

    /// <summary>
    /// A window on another tenant's cluster would quiet nothing of ours and record downtime against
    /// theirs; it is answered as the cluster not being found, and nothing is recorded. The rest are
    /// the page's own rules: a title, an end after the start, a kind it offers, an announcement no
    /// later than the start.
    /// </summary>
    [Fact]
    public async Task CreateMaintenanceWindow_RefusesAStrangersCluster_AndWhatThePageWouldNotSend()
    {
        DateTime start = DateTime.UtcNow.AddDays(5);

        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: $"On their cluster {suffix}", clusterId: strangerClusterId));
        (HttpStatusCode backwards, _, string backwardsRaw) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: $"Backwards {suffix}", startsAt: start, endsAt: start));
        (HttpStatusCode untitled, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: "  "));
        (HttpStatusCode longTitle, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: new string('t', 201)));
        (HttpStatusCode oddKind, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: $"Odd kind {suffix}", kind: "Whenever"));
        (HttpStatusCode lateNotice, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsWrite,
            WindowBody(title: $"Late notice {suffix}", startsAt: start, announcedAt: start.AddHours(1)));
        (HttpStatusCode readOnly, _, _) = await CallAsync("POST", "/api/v1/maintenance-windows", ApiScopes.AlertsRead,
            WindowBody(title: $"Read only {suffix}"));

        theirs.Should().Be(HttpStatusCode.NotFound);
        WindowsTitled($"On their cluster {suffix}").Should().Be(0);
        backwards.Should().Be(HttpStatusCode.BadRequest, backwardsRaw);
        backwardsRaw.Should().Contain("after");
        untitled.Should().Be(HttpStatusCode.BadRequest);
        longTitle.Should().Be(HttpStatusCode.BadRequest);
        oddKind.Should().Be(HttpStatusCode.BadRequest);
        lateNotice.Should().Be(HttpStatusCode.BadRequest);
        readOnly.Should().Be(HttpStatusCode.Forbidden);
        WindowsTitled($"Backwards {suffix}").Should().Be(0);
        WindowsTitled($"Read only {suffix}").Should().Be(0);
    }

    [Fact]
    public async Task DeleteMaintenanceWindow_EndsTheTenantsWindow_AndNotAStrangers()
    {
        (HttpStatusCode theirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/maintenance-windows/{strangerWindowId}", ApiScopes.AlertsWrite);
        (HttpStatusCode deleted, _, string raw) =
            await CallAsync("DELETE", $"/api/v1/maintenance-windows/{windowId}", ApiScopes.AlertsWrite);
        (HttpStatusCode again, _, _) =
            await CallAsync("DELETE", $"/api/v1/maintenance-windows/{windowId}", ApiScopes.AlertsWrite);

        theirs.Should().Be(HttpStatusCode.NotFound);
        StoredWindow(strangerWindowId).Should().NotBeNull();
        deleted.Should().Be(HttpStatusCode.NoContent, raw);
        StoredWindow(windowId).Should().BeNull();
        again.Should().Be(HttpStatusCode.NotFound, "a window that is gone cannot be deleted twice");
    }

    // ── Alertmanager ──

    /// <summary>
    /// A stranger's cluster is not found; one of ours with no Prometheus has no Alertmanager to ask
    /// (a clash with what is there); one with Prometheus gets as far as reaching the cluster, which
    /// here has no kubeconfig, so the reason comes back.
    /// </summary>
    [Fact]
    public async Task ListAlertsAndSilences_AskTheTenantsClustersAlertmanager_AndSayWhyWhenItCannot()
    {
        foreach (string what in new[] { "alerts", "silences" })
        {
            (HttpStatusCode theirs, _, _) = await CallAsync("GET", $"/api/v1/clusters/{strangerClusterId}/{what}", ApiScopes.AlertsRead);
            (HttpStatusCode lab, _, string labRaw) = await CallAsync("GET", $"/api/v1/clusters/{labId}/{what}", ApiScopes.AlertsRead);
            (HttpStatusCode production, _, string productionRaw) =
                await CallAsync("GET", $"/api/v1/clusters/{productionId}/{what}", ApiScopes.AlertsRead);

            theirs.Should().Be(HttpStatusCode.NotFound, what);
            lab.Should().Be(HttpStatusCode.Conflict, labRaw);
            labRaw.Should().Contain("Prometheus");
            production.Should().Be(HttpStatusCode.UnprocessableEntity, productionRaw);
            productionRaw.Should().Contain("kubeconfig");
        }
    }

    [Fact]
    public async Task CreateSilence_ChecksItAsThePageDoes_ThenGoesToTheTenantsAlertmanager()
    {
        string url = $"/api/v1/clusters/{productionId}/silences";

        (HttpStatusCode noMatchers, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody(matchers: Array.Empty<object>()));
        (HttpStatusCode badLabel, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite,
            SilenceBody(matchers: new[] { new { name = "alert name", value = "ApiDown" } }));
        (HttpStatusCode emptyValue, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite,
            SilenceBody(matchers: new[] { new { name = "alertname", value = "" } }));
        (HttpStatusCode noTime, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody(durationHours: 0));
        (HttpStatusCode tooLong, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody(durationHours: 169));
        (HttpStatusCode noComment, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody(comment: " "));
        (HttpStatusCode longComment, _, _) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody(comment: new string('c', 501)));
        (HttpStatusCode readOnly, _, _) = await CallAsync("POST", url, ApiScopes.AlertsRead, SilenceBody());
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", $"/api/v1/clusters/{strangerClusterId}/silences", ApiScopes.AlertsWrite, SilenceBody());
        (HttpStatusCode lab, _, string labRaw) = await CallAsync("POST", $"/api/v1/clusters/{labId}/silences", ApiScopes.AlertsWrite, SilenceBody());
        (HttpStatusCode production, _, string productionRaw) = await CallAsync("POST", url, ApiScopes.AlertsWrite, SilenceBody());

        noMatchers.Should().Be(HttpStatusCode.BadRequest);
        badLabel.Should().Be(HttpStatusCode.BadRequest);
        emptyValue.Should().Be(HttpStatusCode.BadRequest);
        noTime.Should().Be(HttpStatusCode.BadRequest);
        tooLong.Should().Be(HttpStatusCode.BadRequest);
        noComment.Should().Be(HttpStatusCode.BadRequest);
        longComment.Should().Be(HttpStatusCode.BadRequest);
        readOnly.Should().Be(HttpStatusCode.Forbidden);
        theirs.Should().Be(HttpStatusCode.NotFound);
        lab.Should().Be(HttpStatusCode.Conflict, labRaw);
        production.Should().Be(HttpStatusCode.UnprocessableEntity, productionRaw);
        productionRaw.Should().Contain("kubeconfig");
    }

    /// <summary>
    /// Ending a silence early is the Alerting tab's Edit, as making one is. A stranger's cluster is
    /// not found; ours with no Prometheus has no Alertmanager (a clash); production gets as far as
    /// reading its silences, which here ends at the missing kubeconfig. What is decided once
    /// Alertmanager answers is <see cref="SilenceExpiryTests"/>'.
    /// </summary>
    [Fact]
    public async Task ExpireSilence_IsAlertingEdit_AndGoesToTheTenantsAlertmanager()
    {
        Guid silenceId = Guid.NewGuid();
        string url = $"/api/v1/clusters/{productionId}/silences/{silenceId}";

        (HttpStatusCode readOnly, _, _) = await CallAsync("DELETE", url, ApiScopes.AlertsRead);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/clusters/{strangerClusterId}/silences/{silenceId}", ApiScopes.AlertsWrite);
        (HttpStatusCode lab, _, string labRaw) = await CallAsync("DELETE", $"/api/v1/clusters/{labId}/silences/{silenceId}", ApiScopes.AlertsWrite);
        (HttpStatusCode production, _, string productionRaw) = await CallAsync("DELETE", url, ApiScopes.AlertsWrite);

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        theirs.Should().Be(HttpStatusCode.NotFound);
        lab.Should().Be(HttpStatusCode.Conflict, labRaw);
        production.Should().Be(HttpStatusCode.UnprocessableEntity, productionRaw);
        productionRaw.Should().Contain("kubeconfig");
    }
}
