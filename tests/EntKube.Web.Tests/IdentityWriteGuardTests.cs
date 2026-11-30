using EntKube.Web.Data;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant page's "Identity, directory &amp; mail" sections: Keycloak instances and their realms,
/// the theme editor, the Keycloak metrics panel, the OpenLDAP directory and the Stalwart mail
/// server. Opening any of them needs Keycloak: View — the page checks that before it shows the
/// section. What is checked here is everything a person can change once inside: each handler that
/// writes asks the role for the level the change deserves before it touches anything, because a
/// Blazor event reaches the handler whatever the page showed.
/// </summary>
public class IdentityWriteGuardTests
{
    private static readonly string[] Components =
    [
        "Tenants/IdentityTab.razor",
        "Tenants/KeycloakThemeEditor.razor",
        "Tenants/KeycloakMonitoringPanel.razor",
        "Tenants/LdapTab.razor",
        "Tenants/MailTab.razor",
    ];

    private static readonly GuardedWrite[] Writes =
    [
        // ── Keycloak instances ──

        // Opening an instance is something a viewer does, but it used to import the realms that
        // exist in Keycloak into EntKube's own list as it opened. That import is a write, so only
        // somebody who may change the instance makes it; a viewer is shown the realms already known.
        new("Tenants/IdentityTab.razor", "SelectKeycloak", TenantFeature.Keycloak, AccessLevel.Edit),

        // Registering a Keycloak that EntKube did not install brings a new instance under its
        // management, with an admin password in the vault: a top-level thing coming into being.
        new("Tenants/IdentityTab.razor", "RegisterExternal", TenantFeature.Keycloak, AccessLevel.Manage),

        // Setting up an installed instance, and later changing how EntKube reaches it, configures
        // something that already exists — the component install, which needed more, made it.
        new("Tenants/IdentityTab.razor", "ConfigureKeycloak", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveConfig", TenantFeature.Keycloak, AccessLevel.Edit),

        // A realm is the top-level thing of this permission: creating one, and deleting one with
        // every user, client and role in it, take the top level.
        new("Tenants/IdentityTab.razor", "CreateRealm", TenantFeature.Keycloak, AccessLevel.Manage),
        new("Tenants/IdentityTab.razor", "DeleteRealm", TenantFeature.Keycloak, AccessLevel.Manage),

        // Named themes are configuration inside an instance; adding, renaming, copying and removing
        // one is day-to-day work on it.
        new("Tenants/IdentityTab.razor", "CreateNamedTheme", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveNamedThemeMeta", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "DuplicateNamedTheme", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "DeleteNamedTheme", TenantFeature.Keycloak, AccessLevel.Edit),

        // Migrating copies users (without passwords) and themes into this instance and overwrites
        // nothing that is already there.
        new("Tenants/IdentityTab.razor", "ExecuteMigrate", TenantFeature.Keycloak, AccessLevel.Edit),

        // ── Inside a realm: users ──

        // Adding and looking after a realm's users is the daily work of whoever runs the realm.
        new("Tenants/IdentityTab.razor", "AddUser", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveUserProfile", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveUserAttributes", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "ResetUserPassword", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "AddRoleToUser", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "RemoveUserRole", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "AddUserToGroup", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "RemoveUserFromGroup", TenantFeature.Keycloak, AccessLevel.Edit),

        // Deleting a user destroys an identity: its credentials, its sessions, its links to other
        // providers. Creating the same name again makes a different person, so it takes the top level.
        new("Tenants/IdentityTab.razor", "DeleteUser", TenantFeature.Keycloak, AccessLevel.Manage),

        // ── Inside a realm: identity providers, groups, organisations ──

        new("Tenants/IdentityTab.razor", "AddIdp", TenantFeature.Keycloak, AccessLevel.Edit),

        // Keycloak deletes every user's link to a provider along with the provider. Adding it back
        // under the same alias does not bring the links back, so users who signed in only through
        // it are cut off for good — that is destroying identities, and takes the top level.
        new("Tenants/IdentityTab.razor", "DeleteIdp", TenantFeature.Keycloak, AccessLevel.Manage),

        // A group, a role or an organisation can be made again with the same name and members; adding
        // and removing them is realm configuration.
        new("Tenants/IdentityTab.razor", "AddGroup", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "DeleteGroup", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "AddOrg", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "AddRole", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "DeleteRole", TenantFeature.Keycloak, AccessLevel.Edit),

        // ── Inside a realm: themes, settings, backups ──

        new("Tenants/IdentityTab.razor", "ApplyNamedThemeToRealm", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveThemes", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveRealmSettings", TenantFeature.Keycloak, AccessLevel.Edit),

        // Taking a backup and setting its schedule are routine; they stay on the service's own
        // permission, as every per-service backup does.
        new("Tenants/IdentityTab.razor", "CreateBackup", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveSchedule", TenantFeature.Keycloak, AccessLevel.Edit),

        // Restoring overwrites the live realm, and deleting a backup throws away the safety net:
        // neither can be undone.
        new("Tenants/IdentityTab.razor", "RestoreBackup", TenantFeature.Keycloak, AccessLevel.Manage),
        new("Tenants/IdentityTab.razor", "DeleteBackup", TenantFeature.Keycloak, AccessLevel.Manage),

        // ── Inside a realm: clients and their mappers ──

        new("Tenants/IdentityTab.razor", "AddClient", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveClientSettings", TenantFeature.Keycloak, AccessLevel.Edit),

        // Rotating a client's secret is operating it; the new secret is shown because the person
        // just made it.
        new("Tenants/IdentityTab.razor", "RegenerateSecret", TenantFeature.Keycloak, AccessLevel.Edit),

        // Deleting a client destroys an identity the applications using it sign in as; making one
        // with the same name gives a new secret and a new id, so it takes the top level.
        new("Tenants/IdentityTab.razor", "DeleteClient", TenantFeature.Keycloak, AccessLevel.Manage),

        new("Tenants/IdentityTab.razor", "AddMapper", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "SaveMapperEdit", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "DeleteMapper", TenantFeature.Keycloak, AccessLevel.Edit),

        // ── Inside a realm: the customer portal ──

        // Linking an unlinked realm to an app lets that customer's portal manage it: Edit. Linking
        // a realm that another app holds takes it away from that customer, so that branch asks for
        // the top level. Unlinking takes the realm away from its customer just the same — were it
        // only Edit, anybody refused the relink could unlink and link in two steps — so it asks
        // for the top level too.
        new("Tenants/IdentityTab.razor", "LinkApp", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/IdentityTab.razor", "LinkApp", TenantFeature.Keycloak, AccessLevel.Manage),
        new("Tenants/IdentityTab.razor", "UnlinkApp", TenantFeature.Keycloak, AccessLevel.Manage),

        // ── The theme editor ──

        // Saving a theme, its CSS and its images, and attaching it to a realm, change the
        // configuration of an existing instance (and redeploy the theme to a managed one).
        new("Tenants/KeycloakThemeEditor.razor", "SaveVisual", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/KeycloakThemeEditor.razor", "SaveRawCss", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/KeycloakThemeEditor.razor", "ToggleRealmAssignment", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/KeycloakThemeEditor.razor", "HandleUpload", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/KeycloakThemeEditor.razor", "DeleteResource", TenantFeature.Keycloak, AccessLevel.Edit),

        // ── The Keycloak metrics panel ──

        // Applying scrape monitors writes the monitors of every database and component on the
        // cluster, not only this Keycloak's: it is Monitoring's change, as on every other panel.
        new("Tenants/KeycloakMonitoringPanel.razor", "ApplyMonitorsAsync", TenantFeature.Monitoring, AccessLevel.Edit),

        // ── The directory (OpenLDAP) ──

        // The directory exists once the component is installed. Configuring it — the first save
        // included — and re-applying it to the cluster are changes to that existing directory.
        new("Tenants/LdapTab.razor", "SaveConfigAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "ApplyToClusterAsync", TenantFeature.Keycloak, AccessLevel.Edit),

        // Organisational units, users and groups are seed entries EntKube writes into the directory;
        // removing one here removes it from the seed, not from the running directory.
        new("Tenants/LdapTab.razor", "AddOuAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "ConfirmDeleteOu", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "RemoveOuAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "AddUserAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "ConfirmDeleteUser", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "RemoveUserAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "AddGroupAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "ConfirmDeleteGroup", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "RemoveGroupAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/LdapTab.razor", "SaveMembersAsync", TenantFeature.Keycloak, AccessLevel.Edit),

        // ── The mail server (Stalwart) ──

        // Like the directory: the server exists once installed, and saving, re-deploying and
        // re-applying its configuration operate it.
        new("Tenants/MailTab.razor", "SaveConfigAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ApplyManifestAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ConfirmApplyConfiguration", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ApplyConfigurationAsync", TenantFeature.Keycloak, AccessLevel.Edit),

        // Domains and mailboxes are entries in what EntKube applies. Removing one stops EntKube
        // applying it; the mail already delivered stays on the running server.
        new("Tenants/MailTab.razor", "AddDomainAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "SaveDomainAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "SetPrimaryDomainAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ConfirmDeleteDomain", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "RemoveDomainAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "AddAccountAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "SaveAccountAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ConfirmDeleteAccount", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "RemoveAccountAsync", TenantFeature.Keycloak, AccessLevel.Edit),
        new("Tenants/MailTab.razor", "ImportFromLdapAsync", TenantFeature.Keycloak, AccessLevel.Edit),
    ];

    /// <summary>
    /// Not writes, but reveals: a secret value that would otherwise be loaded into the page. Each asks
    /// for Secrets: View before the value reaches the component, not only before it is unmasked —
    /// a masked password input still carries its value to the browser.
    /// </summary>
    private static readonly GuardedWrite[] Reveals =
    [
        // A confidential client's secret, on the client's Credentials tab. The tab opens for
        // anybody, since regenerating the secret lives there; only the fetch of the current one
        // asks, silently, and the tab says it is hidden.
        new("Tenants/IdentityTab.razor", "SwitchClientTab", TenantFeature.Secrets, AccessLevel.View),

        // The realm's stored SMTP password, which an older or external Keycloak returns in plain
        // text on the realm's Settings tab.
        new("Tenants/IdentityTab.razor", "SwitchRealmTab", TenantFeature.Secrets, AccessLevel.View),
    ];

    private static readonly NotAWrite[] NotWrites = [];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    [Fact]
    public void Every_secret_asks_for_Secrets_View_before_it_is_loaded() => WriteGuardSource.AssertGuarded(Reveals);
}
