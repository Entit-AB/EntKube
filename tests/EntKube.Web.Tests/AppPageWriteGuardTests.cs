using System.Text.RegularExpressions;
using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The app page — one app in one environment — and everything it opens: its deployments and their
/// resource tree, the services it is bound to, its vault, its registry credentials and its git
/// access. Every change made there asks first.
///
/// <para>The same page is shown in two places. On the tenant page the person is a member of the
/// tenant and their role's permissions decide, tab by tab (<c>TenantSections.AppTabs</c>). In the
/// customer portal the person is a customer, not a member: there are no permissions to hand down,
/// and the customer's portal role decides instead — a Viewer changes nothing, an Operator runs
/// what is there (sync, apply, restart, retry), and an Admin changes what is there (creates,
/// deletes, settings, values, manifests). Every guard on these pages therefore asks one of the two,
/// depending on where it is shown, and this class holds both answers to the table.</para>
/// </summary>
public partial class AppPageWriteGuardTests
{
    private const string AppPage = "Tenants/AppEnvironmentDetail.razor";
    private const string Tree = "Shared/ResourceTreePanel.razor";
    private const string Vault = "Portal/PortalSecretsDetail.razor";
    private const string Registries = "Shared/DockerRegistriesPanel.razor";
    private const string Resources = "Tenants/AppResourcesPanel.razor";

    private static readonly string[] Components = [AppPage, Tree, Vault, Registries, Resources];

    private static readonly GuardedWrite[] Writes =
    [
        // ── Deployments ──
        // Creating a deployment brings a new one into being, and both ways of removing one take it
        // away — "Delete from cluster" also destroys what it runs. Those are the permission's top
        // level.
        new(AppPage, "CreateDeployment", TenantFeature.Deployments, AccessLevel.Manage),
        new(AppPage, "UnregisterDeployment", TenantFeature.Deployments, AccessLevel.Manage),
        new(AppPage, "DeleteDeploymentFromCluster", TenantFeature.Deployments, AccessLevel.Manage),

        // Everything else on a deployment changes how an existing one is configured or run: its
        // settings, its git source, its manifests and values, whether EntKube manages it, and the
        // day-to-day sync, apply and helm upgrade. That is Edit.
        new(AppPage, "SaveDeployment", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "SaveGitSettings", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "TriggerGitSync", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "AddManifest", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "SaveManifest", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "DeleteManifest", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "ApplyYamlDeployment", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "ToggleDeploymentManagement", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "SaveHelmValues", TenantFeature.Deployments, AccessLevel.Edit),
        new(AppPage, "InstallOrUpgradeHelm", TenantFeature.Deployments, AccessLevel.Edit),

        // A stored Secret manifest holds its values in the clear. Saving over one replaces them,
        // and saving a Secret's YAML into any manifest writes new ones — changing a secret, as it
        // would be in the vault. On the tenant page that also asks Secrets: Edit, on top of the
        // Deployments: Edit every manifest save asks.
        new(AppPage, "SaveManifest", TenantFeature.Secrets, AccessLevel.Edit),

        // Adding a Secret manifest stores new secret values, and removing a stored Secret manifest
        // takes its values away; either is changing a secret just as a save is. A manifest the page
        // has not loaded cannot be told apart, so removing one counts as removing a Secret.
        new(AppPage, "AddManifest", TenantFeature.Secrets, AccessLevel.Edit),
        new(AppPage, "DeleteManifest", TenantFeature.Secrets, AccessLevel.Edit),

        // ── Git access ──
        // The repository URL policies are an allow-list: they decide which repositories this
        // customer may deploy from at all. Adding or removing one is a security decision, so it is
        // the top level. Deleting a credential destroys the stored secret and every deployment
        // using it stops syncing — it cannot be undone. Adding a credential, or setting its
        // token, password or key, changes what is already allowed.
        new(AppPage, "AddRepoPolicy", TenantFeature.GitRepositories, AccessLevel.Manage),
        new(AppPage, "DeleteRepoPolicy", TenantFeature.GitRepositories, AccessLevel.Manage),
        new(AppPage, "DeleteGitCredential", TenantFeature.GitRepositories, AccessLevel.Manage),
        new(AppPage, "AddGitCredential", TenantFeature.GitRepositories, AccessLevel.Edit),
        new(AppPage, "SaveCredentialSecret", TenantFeature.GitRepositories, AccessLevel.Edit),

        // ── Bindings to the tenant's services ──
        // Attaching the app to a database, a broker, a cache, a bucket or an OIDC client, syncing
        // its credentials and detaching it again all happen inside an instance that already
        // exists, and none of them destroys data: that is Edit on that service's permission.
        new(AppPage, "AddDatabaseBindingAppLevel", TenantFeature.Databases, AccessLevel.Edit),
        new(AppPage, "SyncDatabaseBinding", TenantFeature.Databases, AccessLevel.Edit),
        new(AppPage, "RemoveDatabaseBindingAppLevel", TenantFeature.Databases, AccessLevel.Edit),
        new(AppPage, "AddMessagingBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new(AppPage, "SyncMessagingBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new(AppPage, "RemoveMessagingBinding", TenantFeature.Messaging, AccessLevel.Edit),
        new(AppPage, "AddCacheBindingAppLevel", TenantFeature.Cache, AccessLevel.Edit),
        new(AppPage, "SyncCacheBinding", TenantFeature.Cache, AccessLevel.Edit),
        new(AppPage, "RemoveCacheBindingAppLevel", TenantFeature.Cache, AccessLevel.Edit),
        new(AppPage, "AddStorageBinding", TenantFeature.Storage, AccessLevel.Edit),
        new(AppPage, "UnbindStorage", TenantFeature.Storage, AccessLevel.Edit),
        new(AppPage, "AddIdentityBinding", TenantFeature.Keycloak, AccessLevel.Edit),
        new(AppPage, "SyncIdentityBinding", TenantFeature.Keycloak, AccessLevel.Edit),
        new(AppPage, "DetachIdentityBinding", TenantFeature.Keycloak, AccessLevel.Edit),

        // Linking a realm that is linked to nothing changes only this app: Edit. A realm already
        // linked to another app — which may be another customer's — is taken away from it, and
        // that app's portal users lose their realm: the top level. The method asks one or the
        // other, so both rows are here.
        new(AppPage, "LinkRealmToApp", TenantFeature.Keycloak, AccessLevel.Edit),
        new(AppPage, "LinkRealmToApp", TenantFeature.Keycloak, AccessLevel.Manage),

        // ── The resource tree ──
        // Restarting, scaling, deleting a pod, a job or an old ReplicaSet (they come back, or are
        // history), and running or pausing a cron job are day-to-day operation of a deployment.
        new(Tree, "ApplyRestartAsync", TenantFeature.Deployments, AccessLevel.Edit),
        new(Tree, "ApplyScaleAsync", TenantFeature.Deployments, AccessLevel.Edit),
        new(Tree, "ApplyDeleteAsync", TenantFeature.Deployments, AccessLevel.Edit),
        new(Tree, "ApplyTriggerAsync", TenantFeature.Deployments, AccessLevel.Edit),
        new(Tree, "ToggleSuspendCronJobAsync", TenantFeature.Deployments, AccessLevel.Edit),

        // ── The app's vault ──
        // Adding, changing, rescoping, syncing, refreshing from the cluster and rolling back an
        // app secret change the vault: Edit. Deleting one throws away the secret and every version
        // of it, which cannot be undone: the top level.
        new(Vault, "AddSecret", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "AddCertificate", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "AddOAuthClient", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SaveEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SaveCertEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SaveOAuthEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SaveScopeEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "RefreshFromCluster", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "ToggleSync", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SaveSync", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "SyncAllToKubernetes", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "RollbackToVersion", TenantFeature.Secrets, AccessLevel.Edit),
        new(Vault, "DeleteSecret", TenantFeature.Secrets, AccessLevel.Manage),

        // ── Registry credentials ──
        // A registry credential is a container-registry thing wherever the panel is shown: adding
        // one or deleting one is the top level, changing one (its login, its scope, where it is
        // synced) or pushing it to the cluster is Edit.
        new(Registries, "AddCredential", TenantFeature.ContainerRegistry, AccessLevel.Manage),
        new(Registries, "DeleteCredential", TenantFeature.ContainerRegistry, AccessLevel.Manage),
        new(Registries, "SaveEdit", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new(Registries, "SaveScopeEdit", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new(Registries, "SaveSyncConfig", TenantFeature.ContainerRegistry, AccessLevel.Edit),
        new(Registries, "SyncToKubernetes", TenantFeature.ContainerRegistry, AccessLevel.Edit),
    ];

    /// <summary>
    /// Reading a secret's value is not a write, so the ratchet does not look for it — but on the
    /// tenant page it needs Secrets: View on top of the tab's own permission, asked before the
    /// value is loaded. Opening a certificate or OAuth client for editing loads its private key
    /// or client secret into the form, so it asks for the level of the save.
    /// </summary>
    private static readonly GuardedWrite[] Reveals =
    [
        new(AppPage, "ToggleDbCredentials", TenantFeature.Secrets, AccessLevel.View),
        new(AppPage, "RevealDbPassword", TenantFeature.Secrets, AccessLevel.View),
        new(Vault, "RevealSecret", TenantFeature.Secrets, AccessLevel.View),
        new(Vault, "RevealVersion", TenantFeature.Secrets, AccessLevel.View),
        new(Vault, "StartEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new(Registries, "RevealPassword", TenantFeature.Secrets, AccessLevel.View),

        // A Secret's YAML in the resource tree has its data blanked, but it is still the Secret.
        new(Tree, "LoadYamlAsync", TenantFeature.Secrets, AccessLevel.View),

        // The Manifests tab shows the stored manifests, and a stored Secret holds its values in the
        // clear. Without Secrets: View a Secret manifest is blanked before it is kept in the page.
        // Opening one for editing would put the blanked copy in the editor, and saving it would
        // write the blanks over the real values, so that asks Secrets: View too.
        new(AppPage, "LoadManifests", TenantFeature.Secrets, AccessLevel.View),
        new(AppPage, "StartEditManifest", TenantFeature.Secrets, AccessLevel.View),
    ];

    /// <summary>A guarded method, and the portal role it asks for when the page is in the portal.</summary>
    private sealed record PortalRule(string File, string Method, CustomerAccessRole Role);

    private static readonly PortalRule[] PortalRules =
    [
        // A customer's Admin creates and removes deployments and changes what they are: settings,
        // git source, manifests, values and whether EntKube manages them.
        new(AppPage, "CreateDeployment", CustomerAccessRole.Admin),
        new(AppPage, "UnregisterDeployment", CustomerAccessRole.Admin),
        new(AppPage, "DeleteDeploymentFromCluster", CustomerAccessRole.Admin),
        new(AppPage, "SaveDeployment", CustomerAccessRole.Admin),
        new(AppPage, "SaveGitSettings", CustomerAccessRole.Admin),
        new(AppPage, "AddManifest", CustomerAccessRole.Admin),
        new(AppPage, "SaveManifest", CustomerAccessRole.Admin),
        new(AppPage, "DeleteManifest", CustomerAccessRole.Admin),
        new(AppPage, "ToggleDeploymentManagement", CustomerAccessRole.Admin),
        new(AppPage, "SaveHelmValues", CustomerAccessRole.Admin),

        // An Operator runs what is already there: sync from git, apply the manifests, upgrade the
        // release with the values it has.
        new(AppPage, "TriggerGitSync", CustomerAccessRole.Operator),
        new(AppPage, "ApplyYamlDeployment", CustomerAccessRole.Operator),
        new(AppPage, "InstallOrUpgradeHelm", CustomerAccessRole.Operator),

        // The git, service and identity tabs are not offered in the portal today. Should one ever
        // be, its changes are an Admin's, and syncing a binding an Operator's.
        new(AppPage, "AddRepoPolicy", CustomerAccessRole.Admin),
        new(AppPage, "DeleteRepoPolicy", CustomerAccessRole.Admin),
        new(AppPage, "AddGitCredential", CustomerAccessRole.Admin),
        new(AppPage, "DeleteGitCredential", CustomerAccessRole.Admin),
        new(AppPage, "SaveCredentialSecret", CustomerAccessRole.Admin),
        new(AppPage, "AddDatabaseBindingAppLevel", CustomerAccessRole.Admin),
        new(AppPage, "RemoveDatabaseBindingAppLevel", CustomerAccessRole.Admin),
        new(AppPage, "SyncDatabaseBinding", CustomerAccessRole.Operator),
        new(AppPage, "AddMessagingBinding", CustomerAccessRole.Admin),
        new(AppPage, "RemoveMessagingBinding", CustomerAccessRole.Admin),
        new(AppPage, "SyncMessagingBinding", CustomerAccessRole.Operator),
        new(AppPage, "AddCacheBindingAppLevel", CustomerAccessRole.Admin),
        new(AppPage, "RemoveCacheBindingAppLevel", CustomerAccessRole.Admin),
        new(AppPage, "SyncCacheBinding", CustomerAccessRole.Operator),
        new(AppPage, "AddStorageBinding", CustomerAccessRole.Admin),
        new(AppPage, "UnbindStorage", CustomerAccessRole.Admin),
        new(AppPage, "LinkRealmToApp", CustomerAccessRole.Admin),
        new(AppPage, "AddIdentityBinding", CustomerAccessRole.Admin),
        new(AppPage, "DetachIdentityBinding", CustomerAccessRole.Admin),
        new(AppPage, "SyncIdentityBinding", CustomerAccessRole.Operator),

        // The resource tree keeps the rules it always drew its buttons by: restarting, deleting a
        // pod or job, and running or pausing a cron job are an Operator's; scaling is an Admin's.
        new(Tree, "ApplyRestartAsync", CustomerAccessRole.Operator),
        new(Tree, "ApplyDeleteAsync", CustomerAccessRole.Operator),
        new(Tree, "ApplyTriggerAsync", CustomerAccessRole.Operator),
        new(Tree, "ToggleSuspendCronJobAsync", CustomerAccessRole.Operator),
        new(Tree, "ApplyScaleAsync", CustomerAccessRole.Admin),

        // The portal's vault has always been an Admin's to change; any role may read a value,
        // but only an Admin opens the version history or the edit form.
        new(Vault, "AddSecret", CustomerAccessRole.Admin),
        new(Vault, "AddCertificate", CustomerAccessRole.Admin),
        new(Vault, "AddOAuthClient", CustomerAccessRole.Admin),
        new(Vault, "SaveEdit", CustomerAccessRole.Admin),
        new(Vault, "SaveCertEdit", CustomerAccessRole.Admin),
        new(Vault, "SaveOAuthEdit", CustomerAccessRole.Admin),
        new(Vault, "SaveScopeEdit", CustomerAccessRole.Admin),
        new(Vault, "RefreshFromCluster", CustomerAccessRole.Admin),
        new(Vault, "ToggleSync", CustomerAccessRole.Admin),
        new(Vault, "SaveSync", CustomerAccessRole.Admin),
        new(Vault, "SyncAllToKubernetes", CustomerAccessRole.Admin),
        new(Vault, "RollbackToVersion", CustomerAccessRole.Admin),
        new(Vault, "DeleteSecret", CustomerAccessRole.Admin),
        new(Vault, "RevealVersion", CustomerAccessRole.Admin),
        new(Vault, "StartEdit", CustomerAccessRole.Admin),

        // Registry credentials in the portal: an Admin's to change, as the panel's IsAdmin said.
        new(Registries, "AddCredential", CustomerAccessRole.Admin),
        new(Registries, "DeleteCredential", CustomerAccessRole.Admin),
        new(Registries, "SaveEdit", CustomerAccessRole.Admin),
        new(Registries, "SaveScopeEdit", CustomerAccessRole.Admin),
        new(Registries, "SaveSyncConfig", CustomerAccessRole.Admin),
        new(Registries, "SyncToKubernetes", CustomerAccessRole.Admin),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        // DeploymentService.UpdateDeploymentStatusAsync stores the sync and health status worked
        // out from the live resources just fetched — a cache of what the cluster says, refreshed
        // whenever anyone looks. Guarding it would stop a viewer opening the Resources tab.
        new(AppPage, "OpenDeploymentResourcesTab",
            "records the sync/health status computed from the live resources it just read (DeploymentService.UpdateDeploymentStatusAsync); a status cache refreshed on view"),

        // RenderPanel draws the open action panel. It writes nothing; its buttons call
        // ApplyScaleAsync, ApplyRestartAsync, ApplyDeleteAsync and ApplyTriggerAsync, each of which
        // asks before it writes (rows above). The reading counts a method that merely names a
        // writing method as writing, so without this the drawing itself would be flagged.
        new(Tree, "RenderPanel",
            "draws the action panel; writes nothing itself — its buttons call the Apply* handlers, each guarded"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    [Fact]
    public void Every_secret_shown_on_the_tenant_page_asks_for_secrets_first() => WriteGuardSource.AssertGuarded(Reveals);

    // The portal's answer sits in the same condition as the tenant page's: "in the portal ask the
    // customer's role, otherwise ask the permissions". Held to that shape, the portal's check is
    // before the write wherever the tenant page's is.
    [GeneratedRegex(@"\?\s*PortalRoleRules\s*\.\s*Refuses\s*\([^;]*?CustomerAccessRole\.(\w+)[^;]*?\)\s*:\s*PermissionGuard\s*\.\s*Refuses\s*\(")]
    private static partial Regex PortalBranch();

    [Fact]
    public void Every_write_in_the_portal_asks_the_customers_role()
    {
        List<string> problems = [];

        foreach (PortalRule rule in PortalRules)
        {
            List<WriteGuardSource.Method> named = [.. WriteGuardSource.Methods(WriteGuardSource.Read(rule.File)).Where(m => m.Name == rule.Method)];

            if (named.Count == 0)
            {
                problems.Add($"{rule.File}: has no method {rule.Method}");
                continue;
            }

            foreach (WriteGuardSource.Method method in named)
            {
                List<string> asked = [.. PortalBranch().Matches(method.Body).Select(m => m.Groups[1].Value)];

                if (!asked.Contains(rule.Role.ToString()))
                {
                    string found = asked.Count == 0 ? "nothing" : string.Join(", ", asked);
                    problems.Add($"{rule.File}: {rule.Method} should ask the portal role {rule.Role} (IsPortalView ? PortalRoleRules.Refuses(...) : PermissionGuard.Refuses(...)); it asks {found}");
                }
            }
        }

        problems.Should().BeEmpty();
    }

    [Fact]
    public void Every_guarded_write_has_a_portal_answer()
    {
        // A write added to the table without deciding what a customer may do would fall to
        // whatever the code happens to do in the portal. Each one is decided here.
        List<string> undecided = [.. Writes
            .Where(w => !PortalRules.Any(p => p.File == w.File && p.Method == w.Method))
            .Select(w => $"{w.File}: {w.Method}")
            .Distinct()];

        undecided.Should().BeEmpty();
    }
}
