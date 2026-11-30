using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The databases section of the tenant page: PostgreSQL clusters run by CloudNativePG, MongoDB
/// clusters, PostgreSQL servers registered from elsewhere, and the metrics panel under a CNPG
/// cluster. Every button that changes something asks the role first, in the handler — a Blazor
/// event reaches the server whatever the page showed, so hiding a button is never the guard.
///
/// <para>The levels follow one rule. Day-to-day running of something that already exists is
/// Databases: Edit. Bringing a top-level database server into EntKube or taking it away, and
/// anything that destroys data or cannot be undone, is Databases: Manage. Reading a password out
/// of the vault onto the screen is Secrets: View on top of the section.</para>
///
/// <para>What the source reading cannot see: some writes start with a verb the shared reading
/// does not count as a write (Fetch, Migrate, Expand, Reapply, Cleanup, Drop, Resize, Major). They
/// are held here all the same — the table below asks each of them for its guard — but a new
/// handler of that kind would not be flagged by the completeness check on its own.</para>
/// </summary>
public class DatabaseWriteGuardTests
{
    private const string Tab = "Tenants/DatabaseTab.razor";
    private const string Panel = "Tenants/DatabaseMonitoringPanel.razor";

    private static readonly string[] Components = [Tab, Panel];

    private static readonly GuardedWrite[] Writes =
    [
        // ── PostgreSQL (CloudNativePG): the top-level things and what cannot be undone ──
        // Creating, adopting, deleting or unregistering a database cluster brings a top-level
        // database into EntKube or takes it away. A restore makes a whole new cluster (or, from a
        // backup, can overwrite the live one in place), dropping a database destroys its data, and
        // cleaning up old backups takes them out of the restore picker for good. A MAJOR version
        // upgrade restores into a new cluster, swaps the names and removes the old one — there is
        // no way back — so it asks for the top level; a minor one is a rolling update.
        new(Tab, "CreateCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ImportCnpgCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "UnregisterCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteRestore", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteBackupRestore", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteUpgrade", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteDatabase", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "CleanupBackups", TenantFeature.Databases, AccessLevel.Manage),

        // ── PostgreSQL (CloudNativePG): running a cluster that exists ──
        // Restarting, taking a backup, setting the schedule, growing the volumes, re-applying the
        // generated manifest, a minor upgrade, adding or adopting an app's database inside the
        // cluster, syncing or rotating its credentials, repairing ownership or a stuck Liquibase
        // lock, and copying the operator's own superuser secret into the vault (only the user
        // name is shown) are all day-to-day operation.
        new(Tab, "ExecuteUpgrade", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "RestartCnpgCluster", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "TriggerBackup", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SaveBackupSettings", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ExpandCnpgStorage", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ReapplyCnpgConfiguration", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "AddDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ImportCnpgDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SyncDatabaseCredentialsToK8s", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "RotateDatabasePassword", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "FixDatabaseOwnerPermissions", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ReleaseLiquibaseLock", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "FetchClusterSuperuserPassword", TenantFeature.Databases, AccessLevel.Edit),

        // Showing a database's credentials puts its password and connection string on the screen.
        new(Tab, "ToggleDatabaseCredentials", TenantFeature.Secrets, AccessLevel.View),

        // ── MongoDB: the top-level things and what cannot be undone ──
        // Registering, creating, deleting or unregistering a cluster is the top level. Every
        // restore runs mongorestore --drop into a live cluster (from a backup, from Atlas, from an
        // external cluster), and migrating one database does the same into a name that may
        // already exist on the target — each can overwrite data that is there. Dropping a
        // database destroys it; cleaning up old backups removes their records, so they can no
        // longer be restored from here. A MAJOR version upgrade cannot be rolled back.
        new(Tab, "RegisterMongoCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "CreateMongoCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteMongoCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "UnregisterMongoCluster", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteMongoRestore", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "StartAtlasRestore", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteMongoMigrate", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteMongoDatabaseMigrate", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteMongoDatabase", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "CleanupMongoBackups", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "ExecuteMongoUpgrade", TenantFeature.Databases, AccessLevel.Manage),

        // ── MongoDB: running a cluster that exists ──
        new(Tab, "ExecuteMongoUpgrade", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ExecuteMongoResize", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "RestartMongoCluster", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "TriggerMongoBackup", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SaveMongoBackupSettings", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SaveMongoExtSettings", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "TrackExternalDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "AddMongoDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "UnregisterMongoDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SyncMongoDatabaseCredentials", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "RotateMongoDatabasePassword", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "FetchMongoAdminPassword", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ToggleMongoDatabaseCredentials", TenantFeature.Secrets, AccessLevel.View),

        // ── Registered PostgreSQL servers: the top-level things and what cannot be undone ──
        // Registering or deleting an instance is the top level. Dropping a database removes it
        // and its role from the server. Deleting a dump removes the backup object from S3.
        // Restoring a dump and migrating a database both CREATE then load into the name given —
        // and the psql session does not stop when CREATE fails because the name exists, so the
        // dump goes into whatever database already has that name.
        new(Tab, "RegisterPgInstance", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteRegPgInstance", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DropRegPgDatabase", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "DeleteRegPgDump", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "RestoreRegPgDump", TenantFeature.Databases, AccessLevel.Manage),
        new(Tab, "MigrateRegPgToCnpg", TenantFeature.Databases, AccessLevel.Manage),

        // ── Registered PostgreSQL servers: running an instance that exists ──
        // Creating or adopting an app database inside it, unregistering one (the data stays on
        // the server), syncing or rotating its credentials and taking a dump.
        new(Tab, "CreateRegPgDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ImportRegPgDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "UnregisterRegPgDatabase", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "SyncRegPgCredentials", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "RotateRegPgPassword", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "CreateRegPgDump", TenantFeature.Databases, AccessLevel.Edit),
        new(Tab, "ViewRegPgCredentials", TenantFeature.Secrets, AccessLevel.View),

        // ── The metrics panel under a CNPG cluster ──
        // Applying the scrape monitors writes ServiceMonitors and PodMonitors for every database
        // and component on the Kubernetes cluster: monitoring configuration, not the database.
        new(Panel, "ApplyMonitors", TenantFeature.Monitoring, AccessLevel.Edit),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        new(Tab, "TestRegPgConnection",
            "RegisteredPostgresService.TestConnectionAsync runs SELECT 1 on the admin pod with ChangeIntent.Read; it changes nothing"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    /// <summary>
    /// An upgrade asks for Manage or Edit by whether it crosses a major version. The ratchet sees
    /// that both questions are in the handler; this holds the decision between them, which a
    /// reading of the source cannot. A version that cannot be read asks the larger question.
    /// </summary>
    [Theory]
    [InlineData("17.4", "18.1", true)]
    [InlineData("17", "18", true)]
    [InlineData("18.1", "18.3", false)]
    [InlineData("18", "18.3", false)]
    [InlineData("7.0.12", "8.2.9", true)]
    [InlineData("8.0.4", "8.2.9", false)]
    [InlineData("16-bookworm", "16.4", false)]
    [InlineData(null, "18", true)]
    [InlineData("latest", "18", true)]
    [InlineData("17.4", "", true)]
    public void An_upgrade_is_major_when_it_crosses_a_major_version(string? current, string? target, bool major) =>
        EntKube.Web.Components.Pages.Tenants.DatabaseTab.IsMajorVersionChange(current, target).Should().Be(major);
}
