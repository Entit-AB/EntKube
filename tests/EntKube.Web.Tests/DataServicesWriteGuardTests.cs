using System.Text.RegularExpressions;
using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant page's data services — search, cache, storage, messaging (RabbitMQ and Kafka) and
/// the container registry. Every button in these sections that changes something asks the
/// person's role first, in the handler, because a Blazor event reaches the server whatever the
/// page showed.
///
/// <para>The levels follow one rule. <b>Edit</b> is the day-to-day: change how an existing thing
/// runs, add or remove what lives inside it (a user, a binding, a topic, a policy), sync, take a
/// backup. <b>Manage</b> brings a top-level thing into being or takes it away, and covers
/// anything that destroys data or cannot be undone. A secret shown on the page also needs
/// <b>Secrets &amp; certificates: View</b>, asked before the secret is fetched — except a secret the
/// person has just minted by a write, which they may see at the write's level.</para>
/// </summary>
public class DataServicesWriteGuardTests
{
    private static readonly string[] Components =
    [
        "Tenants/SearchTab.razor",
        "Tenants/CacheTab.razor",
        "Tenants/StorageTab.razor",
        "Tenants/StorageBrowser.razor",
        "Tenants/MessagingTab.razor",
        "Tenants/RabbitMQMonitoringPanel.razor",
        "Tenants/KafkaTab.razor",
        "Tenants/RegistryTab.razor",
    ];

    private static readonly GuardedWrite[] Writes =
    [
        // ── Search (Elasticsearch), under the Databases permission ──────────────────────────

        // Creating a search cluster brings a new top-level database into being; changing the
        // size or settings of one that exists is day-to-day. The same form does both, so the
        // guard branches on which it is.
        new("Tenants/SearchTab.razor", "SaveFormAsync", TenantFeature.Databases, AccessLevel.Manage),
        new("Tenants/SearchTab.razor", "SaveFormAsync", TenantFeature.Databases, AccessLevel.Edit),

        // Deleting a cluster takes away Kibana, every index and the volumes with it. Deleting a
        // Kibana space throws away every dashboard and saved search in it, and an upgrade cannot
        // be rolled back — Elasticsearch never downgrades. All three are the top level.
        new("Tenants/SearchTab.razor", "DeleteClusterAsync", TenantFeature.Databases, AccessLevel.Manage),
        new("Tenants/SearchTab.razor", "DeleteSpaceAsync", TenantFeature.Databases, AccessLevel.Manage),
        new("Tenants/SearchTab.razor", "RunUpgradeAsync", TenantFeature.Databases, AccessLevel.Manage),

        // The upgrade's confirmation asks the same before it opens, so nobody is shown a question
        // they may not answer.
        new("Tenants/SearchTab.razor", "ConfirmUpgrade", TenantFeature.Databases, AccessLevel.Manage),

        // A restore in place replaces live indices, so it is the top level; a restore beside the
        // live data writes new restored-* indices and touches nothing that is there.
        new("Tenants/SearchTab.razor", "RunRestoreAsync", TenantFeature.Databases, AccessLevel.Manage),
        new("Tenants/SearchTab.razor", "RunRestoreAsync", TenantFeature.Databases, AccessLevel.Edit),

        // The restore button asks the same, branch for branch: a side-by-side restore starts
        // straight from it, without a confirmation in between.
        new("Tenants/SearchTab.razor", "ConfirmRestore", TenantFeature.Databases, AccessLevel.Manage),
        new("Tenants/SearchTab.razor", "ConfirmRestore", TenantFeature.Databases, AccessLevel.Edit),

        // Everything that lives inside a cluster — lifecycle policies, snapshots and their
        // schedule, spaces, users, app bindings, data views, ingest pipelines, links to other
        // clusters, the metrics exporter — is added, re-applied and removed day-to-day. Removing a
        // policy, a data view or a link leaves the indices themselves untouched. Simulating a
        // pipeline starts a Job on the cluster, so it is the pipeline editor's too.
        new("Tenants/SearchTab.razor", "AddPolicyAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "ApplyPoliciesAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DeletePolicyAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "SaveSnapshotsAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DisableSnapshotsAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "RunSnapshotNowAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "AddSpaceAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "ApplySpaceAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "AddUserAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "ApplyUserAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DeleteUserAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "AddBindingAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "SyncBindingAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "RemoveBindingAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "AddDataViewAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "ApplyDataViewAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DeleteDataViewAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "SavePipelineAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "SimulatePipelineAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DeletePipelineAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "AddRemoteAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "RemoveRemoteAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "EnableMonitoringAsync", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/SearchTab.razor", "DisableMonitoringAsync", TenantFeature.Databases, AccessLevel.Edit),

        // Resetting a user's password is a credential rotation. The new password is shown once,
        // and a person who has just minted it may see it at the rotation's level alone.
        new("Tenants/SearchTab.razor", "ResetUserPasswordAsync", TenantFeature.Databases, AccessLevel.Edit),

        // The elastic superuser's password and an existing user's password are secrets that
        // already exist: showing them takes Secrets & certificates: View, asked before they are
        // fetched.
        new("Tenants/SearchTab.razor", "RevealPasswordAsync", TenantFeature.Secrets, AccessLevel.View),
        new("Tenants/SearchTab.razor", "RevealUserPasswordAsync", TenantFeature.Secrets, AccessLevel.View),

        // ── Cache (Redis) ───────────────────────────────────────────────────────────────────

        // A Redis cluster is the top-level thing of the Cache permission.
        new("Tenants/CacheTab.razor", "CreateCluster", TenantFeature.Cache, AccessLevel.Manage),
        new("Tenants/CacheTab.razor", "DeleteCluster", TenantFeature.Cache, AccessLevel.Manage),

        // Switching a cluster to per-app users, and adding, syncing, re-prefixing or removing an
        // app's binding, all change how an existing cluster is used.
        new("Tenants/CacheTab.razor", "SwitchToPerAppUsers", TenantFeature.Cache, AccessLevel.Edit),
        new("Tenants/CacheTab.razor", "AddBinding", TenantFeature.Cache, AccessLevel.Edit),
        new("Tenants/CacheTab.razor", "SavePrefix", TenantFeature.Cache, AccessLevel.Edit),
        new("Tenants/CacheTab.razor", "SyncBinding", TenantFeature.Cache, AccessLevel.Edit),
        new("Tenants/CacheTab.razor", "RemoveBinding", TenantFeature.Cache, AccessLevel.Edit),

        // The admin password is fetched from the vault into the page: a secret.
        new("Tenants/CacheTab.razor", "ShowCredentials", TenantFeature.Secrets, AccessLevel.View),

        // ── Storage ─────────────────────────────────────────────────────────────────────────

        // A storage link (and the bucket behind a Cleura or CubeFS one) is the top-level thing of
        // the Storage permission: registering, provisioning and removing them is the top level,
        // and so is deleting a bucket with every object in it.
        new("Tenants/StorageTab.razor", "RegisterMinioTenant", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageTab.razor", "SaveLink", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageTab.razor", "DeleteLink", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageTab.razor", "DeleteCleuraS3Bucket", TenantFeature.Storage, AccessLevel.Manage),

        // Rotating a link's keys and changing a bucket's CORS rules or access policy change how
        // an existing bucket is reached.
        new("Tenants/StorageTab.razor", "RotateCredentials", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageTab.razor", "SaveCors", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageTab.razor", "RemoveCors", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageTab.razor", "SavePolicy", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageTab.razor", "RemovePolicy", TenantFeature.Storage, AccessLevel.Edit),

        // In the bucket browser, uploading a new file adds to a bucket day-to-day. Uploading one
        // whose name is already there replaces the object that was, and the old content is gone:
        // that destroys data, so it is the top level. The guard branches on which it is.
        new("Tenants/StorageBrowser.razor", "HandleFileUpload", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageBrowser.razor", "HandleFileUpload", TenantFeature.Storage, AccessLevel.Edit),

        // Making a folder adds to a bucket day-to-day, and a shared link hands the object to
        // anyone who holds it, so it is not for a viewer.
        new("Tenants/StorageBrowser.razor", "CreateFolder", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageBrowser.razor", "OnFolderNameKeyDown", TenantFeature.Storage, AccessLevel.Edit),
        new("Tenants/StorageBrowser.razor", "GenerateLink", TenantFeature.Storage, AccessLevel.Edit),

        // Deleting objects destroys stored data for good.
        new("Tenants/StorageBrowser.razor", "DeleteObject", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageBrowser.razor", "DeleteFolder", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageBrowser.razor", "DeleteSelected", TenantFeature.Storage, AccessLevel.Manage),

        // Each delete asks before its confirmation opens, too; the delete itself asks again,
        // because a confirmation can outlive the role that opened it.
        new("Tenants/StorageBrowser.razor", "RequestDeleteObject", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageBrowser.razor", "RequestDeleteFolder", TenantFeature.Storage, AccessLevel.Manage),
        new("Tenants/StorageBrowser.razor", "RequestDeleteSelected", TenantFeature.Storage, AccessLevel.Manage),

        // ── Messaging (RabbitMQ) ────────────────────────────────────────────────────────────

        // A broker is the top-level thing: provisioning one, adopting the ones found on the
        // clusters, and deleting one (or stopping tracking an adopted one) are the top level.
        // So are restoring definitions over a live broker and deleting a backup.
        new("Tenants/MessagingTab.razor", "CreateCluster", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "DiscoverClusters", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "DeleteCluster", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "ExecuteRestore", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "DeleteBackup", TenantFeature.Messaging, AccessLevel.Manage),

        // Deleting a vhost, queue or exchange takes its dependents and their queued messages with
        // it; deleting a routing binding removes only a route.
        new("Tenants/MessagingTab.razor", "ConfirmCascadeDelete", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "ConfirmCascadeDelete", TenantFeature.Messaging, AccessLevel.Edit),

        // The broker's edit form resizes it, which is day-to-day, but it also carries the RabbitMQ
        // version. A jump to another major version cannot be taken back, so that edit is the top
        // level; the guard branches on which it is.
        new("Tenants/MessagingTab.razor", "SaveClusterEdit", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/MessagingTab.razor", "SaveClusterEdit", TenantFeature.Messaging, AccessLevel.Edit),

        // Adding topology, users and permissions, binding apps, backing up and scheduling backups,
        // and copying the admin secret into the vault are the day-to-day.
        new("Tenants/MessagingTab.razor", "CreateVhost", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "CreateQueue", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "CreateExchange", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "CreateRoutingBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "CreateUser", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "DeleteUser", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "SetPermission", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "CreateAppLink", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "SyncAppLink", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "DeleteAppLink", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "TriggerBackup", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "SaveSchedule", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/MessagingTab.razor", "SyncCredentials", TenantFeature.Messaging, AccessLevel.Edit),

        // The broker's admin password is fetched from the vault into the page: a secret.
        new("Tenants/MessagingTab.razor", "LoadCredentials", TenantFeature.Secrets, AccessLevel.View),

        // Applying scrape monitors writes the monitors of every service on the Kubernetes
        // cluster, not only this broker's: that is monitoring configuration, wherever it is shown.
        new("Tenants/RabbitMQMonitoringPanel.razor", "ApplyMonitorsAsync", TenantFeature.Monitoring, AccessLevel.Edit),

        // ── Messaging (Kafka) ───────────────────────────────────────────────────────────────

        // A Kafka cluster is a top-level broker, and deleting a topic throws its messages away.
        new("Tenants/KafkaTab.razor", "CreateCluster", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/KafkaTab.razor", "DeleteCluster", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/KafkaTab.razor", "DeleteTopic", TenantFeature.Messaging, AccessLevel.Manage),

        // The edit form resizes a cluster, which is day-to-day, but it also carries the Kafka
        // version. A jump to another major version cannot be taken back, so that edit is the top
        // level; the guard branches on which it is.
        new("Tenants/KafkaTab.razor", "SaveEdit", TenantFeature.Messaging, AccessLevel.Manage),
        new("Tenants/KafkaTab.razor", "SaveEdit", TenantFeature.Messaging, AccessLevel.Edit),

        // Adding topics, users and app bindings, syncing and removing them, are the day-to-day.
        new("Tenants/KafkaTab.razor", "AddTopic", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/KafkaTab.razor", "AddUser", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/KafkaTab.razor", "DeleteUser", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/KafkaTab.razor", "AddBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/KafkaTab.razor", "SyncBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new("Tenants/KafkaTab.razor", "RemoveBinding", TenantFeature.Messaging, AccessLevel.Edit),

        // ── Container registry (Harbor) ─────────────────────────────────────────────────────

        // Deleting a project deletes the images in it.
        new("Tenants/RegistryTab.razor", "DeleteProject", TenantFeature.ContainerRegistry, AccessLevel.Manage),

        // Projects, their links to apps, replication endpoints and rules, webhooks and robot
        // accounts are what lives inside an existing Harbor. A robot's secret is shown once, to
        // the person who just created it, at the creation's level.
        new("Tenants/RegistryTab.razor", "CreateProject", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "LinkProjectToApp", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "UnlinkProject", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "CreateRegistry", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "DeleteRegistry", TenantFeature.ContainerRegistry, AccessLevel.Edit),

        // Connecting a Harbor to the image cache beside EntKube adds one endpoint and one project
        // and removes nothing — the same level as adding either of them by hand.
        new("Tenants/RegistryTab.razor", "ConnectImageCache", TenantFeature.ContainerRegistry, AccessLevel.Edit),

        new("Tenants/RegistryTab.razor", "CreateReplication", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "DeleteReplication", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "TriggerReplication", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "CreateWebhook", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "DeleteWebhook", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "CreateRobot", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new("Tenants/RegistryTab.razor", "DeleteRobot", TenantFeature.ContainerRegistry, AccessLevel.Edit),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        // RabbitMQService.ReconcileStatusAsync reads the broker's live state and records it on the
        // broker's row (Running or Failed, and the replica note) — what anyone looking at the
        // section would see anyway. It changes nothing on the cluster.
        new("Tenants/MessagingTab.razor", "RefreshClusterStatus",
            "records the broker's live status on its row (RabbitMQService.ReconcileStatusAsync); changes nothing on the cluster"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    // ───────────────────────────── What the table cannot see ─────────────────────────────

    // The ratchet finds a guard by its words: a call to PermissionGuard.Refuses naming the right
    // permission, before the write. It does not read what the handler does with the answer. A
    // guard whose answer is thrown away, or turned round with a "not", still reads as a guard to
    // it, and the write goes ahead for the very person it refuses. Most of these pages cannot be
    // rendered in a test, so the shape of the question is held here instead: every refusal is the
    // whole condition of an if (or both arms of a level that depends on the input), and that if
    // leaves the handler.
    private const string Refusal = @"PermissionGuard\s*\.\s*Refuses\s*\([^()]*\)";

    private static readonly Regex RefusalLeaves = new(
        $@"\bif\s*\(\s*{Refusal}\s*\)\s*\{{[^{{}}]*\breturn\s*;[^{{}}]*\}}");

    private static readonly Regex BranchedRefusalLeaves = new(
        $@"\bif\s*\([^?;{{}}]*\?\s*{Refusal}\s*:\s*{Refusal}\s*\)\s*\{{[^{{}}]*\breturn\s*;[^{{}}]*\}}");

    [Fact]
    public void Every_refusal_stops_the_handler_it_is_asked_in()
    {
        List<string> problems = [];

        foreach (string file in Components)
        {
            string masked = WriteGuardSource.Mask(WriteGuardSource.Read(file));

            // Every question asked anywhere on the page, and the ones asked in a shape that
            // leaves the handler when the answer is no. The two counts must agree.
            int asked = Regex.Matches(masked, Refusal).Count;
            int leaving = RefusalLeaves.Matches(masked).Count + (2 * BranchedRefusalLeaves.Matches(masked).Count);

            if (asked != leaving)
            {
                problems.Add($"{file}: asks {asked} time(s), but only {leaving} refusal(s) leave the handler");
            }
        }

        problems.Should().BeEmpty("a refusal that does not stop the handler lets the write through");
    }

    // A level that depends on the input is asked as "condition ? one level : the other". The
    // table lists both levels, so it cannot tell when the condition is the wrong way round — a
    // restore in place asked at Edit, a new cluster created at Edit. Each one is written out here,
    // condition and all.
    private static readonly (string File, string Method, string Condition, AccessLevel WhenTrue, AccessLevel WhenFalse)[] LevelsByInput =
    [
        // A new search cluster (nothing being edited) is the top level; resizing one is Edit.
        ("Tenants/SearchTab.razor", "SaveFormAsync", "editingId is null", AccessLevel.Manage, AccessLevel.Edit),

        // A restore in place replaces live indices; one beside them touches nothing live.
        ("Tenants/SearchTab.razor", "RunRestoreAsync", "restoreInPlace", AccessLevel.Manage, AccessLevel.Edit),
        ("Tenants/SearchTab.razor", "ConfirmRestore", "restoreInPlace", AccessLevel.Manage, AccessLevel.Edit),

        // Deleting a routing binding removes a route; a vhost, queue or exchange takes messages.
        ("Tenants/MessagingTab.razor", "ConfirmCascadeDelete", "cascadeKind == \"binding\"", AccessLevel.Edit, AccessLevel.Manage),

        // An edit that moves a broker to another major version cannot be taken back; one that
        // keeps the major version is a resize or a rolling patch.
        ("Tenants/KafkaTab.razor", "SaveEdit", "isMajorUpgrade", AccessLevel.Manage, AccessLevel.Edit),
        ("Tenants/MessagingTab.razor", "SaveClusterEdit", "isMajorUpgrade", AccessLevel.Manage, AccessLevel.Edit),

        // An upload over an object that is already there throws the old content away; one under
        // a new name only adds.
        ("Tenants/StorageBrowser.razor", "HandleFileUpload", "overwrites", AccessLevel.Manage, AccessLevel.Edit),
    ];

    [Fact]
    public void A_level_that_depends_on_the_input_asks_the_top_level_for_the_destructive_case()
    {
        List<string> problems = [];

        foreach ((string file, string method, string condition, AccessLevel whenTrue, AccessLevel whenFalse) in LevelsByInput)
        {
            string body = WholeBodyOf(file, method);
            string expected =
                $@"if\s*\(\s*{Regex.Escape(condition).Replace(@"\ ", @"\s+")}\s*\?\s*PermissionGuard\.Refuses\([^()]*AccessLevel\.{whenTrue}\b[^()]*\)\s*:\s*PermissionGuard\.Refuses\([^()]*AccessLevel\.{whenFalse}\b[^()]*\)\s*\)";

            if (!Regex.IsMatch(body, expected))
            {
                problems.Add($"{file}: {method} should ask {whenTrue} when {condition}, and {whenFalse} otherwise");
            }
        }

        problems.Should().BeEmpty();
    }

    // A secret is revealed by a read, which the ratchet does not count as a write — so it accepts
    // the Secrets question anywhere in the method, even after the secret has been fetched into the
    // page. The question has to come before the fetch: once the value is in the component's state,
    // one render is all it takes to send it to the browser.
    private static readonly (string File, string Method, string Fetch)[] SecretReads =
    [
        ("Tenants/SearchTab.razor", "RevealPasswordAsync", "GetElasticPasswordAsync"),
        ("Tenants/SearchTab.razor", "RevealUserPasswordAsync", "GetUserPasswordAsync"),
        ("Tenants/CacheTab.razor", "ShowCredentials", "GetCredentialsAsync"),
        ("Tenants/MessagingTab.razor", "LoadCredentials", "GetVaultCredentialsAsync"),
    ];

    [Fact]
    public void A_secret_is_asked_for_before_it_is_fetched()
    {
        List<string> problems = [];

        foreach ((string file, string method, string fetch) in SecretReads)
        {
            string body = WholeBodyOf(file, method);
            Match asked = Regex.Match(body, @"PermissionGuard\.Refuses\([^()]*TenantFeature\.Secrets\s*,\s*AccessLevel\.View\b");
            Match fetched = Regex.Match(body, $@"\.\s*{Regex.Escape(fetch)}\s*\(");

            fetched.Success.Should().BeTrue($"{file}: {method} should still fetch the secret through {fetch}");

            if (!asked.Success || asked.Index > fetched.Index)
            {
                problems.Add($"{file}: {method} fetches the secret through {fetch} before it asks Secrets: View");
            }
        }

        problems.Should().BeEmpty();
    }

    // The method's own text, comments and strings left in, so a condition such as
    // cascadeKind == "binding" can be read.
    private static string WholeBodyOf(string file, string method)
    {
        string source = WriteGuardSource.Read(file);
        WriteGuardSource.Method found = WriteGuardSource.Methods(source).Single(m => m.Name == method);
        return source[found.Start..found.End];
    }
}
