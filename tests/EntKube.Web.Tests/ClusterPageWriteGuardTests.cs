using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Services.Upgrades;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The cluster page: one cluster's components, nodes, bootstrap runs, CA trust, VPN, policies,
/// monitoring and networking. Opening it needs Clusters: View, and each tab asks for its own
/// subject's View (<c>TenantSections.ClusterTabs</c>). This is the other half: every handler on
/// those tabs that changes something asks for the permission of the thing it changes, at the
/// level the change deserves, before it changes it.
///
/// <para>A write on a tab belongs to that tab's subject: the VPN tab's writes are VPN's, the
/// policies tab's are Governance's, the monitoring tab's are Monitoring's (and silencing an alert
/// is Alerting's, wherever it is done from). The components, nodes, bootstrap and CA-trust tabs
/// are the cluster's own.</para>
/// </summary>
public class ClusterPageWriteGuardTests
{
    private const string Detail = "Tenants/ClusterDetail.razor";
    private const string Nodes = "Tenants/ClusterNodes.razor";
    private const string Bootstrap = "Tenants/ClusterBootstrapPanel.razor";
    private const string CaTrust = "Tenants/CaTrustTab.razor";
    private const string ClientCa = "Tenants/ClientCaTrustPanel.razor";
    private const string Headscale = "Tenants/HeadscaleVpnTab.razor";
    private const string Kyverno = "Tenants/TenantKyvernoPoliciesTab.razor";
    private const string Alerts = "Tenants/AlertPanel.razor";
    private const string Monitors = "Tenants/ScrapeMonitorsPanel.razor";
    private const string Networking = "Tenants/NetworkingTab.razor";
    private const string Unregister = "Tenants/ClusterUnregisterConfirm.razor";
    private const string Machines = "Tenants/BareMetalMachinesPanel.razor";

    private static readonly string[] Components =
        [Detail, Nodes, Bootstrap, CaTrust, ClientCa, Headscale, Kyverno, Alerts, Monitors, Networking, Unregister, Machines];

    private static readonly GuardedWrite[] Writes =
    [
        // ── The cluster itself, and what is installed on it ──
        //
        // Unregistering the cluster makes EntKube forget its kubeconfig, components and routes; it
        // happens in the page's confirmation, which works out first what goes with it. Removing the
        // deployment records and links that still use the cluster, which the confirmation offers,
        // is the deployments' top level as well. Adding a component (from the catalog or a custom chart), installing it, uninstalling it
        // and removing its record (secrets included) bring a thing onto the cluster or take it
        // away, so they take the permission's top level. Saving a form and installing in one click
        // is an install. Repairing missing Gateway API CRDs registers and installs a new component.
        //
        // The component forms also configure Keycloak, Harbor, OpenLDAP, the mail stack, Loki,
        // Mimir, Tempo and Velero, and write the form's secret fields into the vault. Those are
        // accepted at the cluster's level: the form IS the component's configuration, and the
        // pages of those services do not install anything.
        // A cluster built on the customer's own machines. Adding a machine configures hardware and,
        // for a control plane, changes who holds the cluster's state; removing one wipes it. Both
        // are the cluster's top level. Looking at the control plane only reads.
        new(Machines, "AddMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "RemoveMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "RestartMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "RestartAllMachines", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "StopRestartingAll", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "UpgradeMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "UpgradeAllMachines", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "UpgradeKubernetes", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "StopUpgradingKubernetes", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SetSnapshotDestination", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SetSnapshotSchedule", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "LookAtOsPatches", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "OpenEnrolment", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "CloseEnrolment", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SetAutoscaling", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SetAutoscalingRange", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "CloseAutoscaling", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "AddPowerSwitch", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "CheckPowerSwitch", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SwitchPowerOn", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "SwitchPowerOff", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "ForgetPowerSwitch", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "AcceptWaitingMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "ForgetWaitingMachine", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "TakeSnapshot", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "RestoreFromSnapshot", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "DecommissionCluster", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "RenewCertificates", TenantFeature.Clusters, AccessLevel.Manage),
        new(Machines, "InstallEssentials", TenantFeature.Clusters, AccessLevel.Manage),
        new(Unregister, "UnregisterAsync", TenantFeature.Clusters, AccessLevel.Manage),
        new(Unregister, "UnregisterAsync", TenantFeature.Deployments, AccessLevel.Manage),
        new(Detail, "RegisterCatalogComponent", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "RegisterCustomComponent", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "InstallComponent", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "SaveAndInstall", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "UninstallComponent", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "DeleteComponent", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "RepairMissingGatewayApiCrds", TenantFeature.Clusters, AccessLevel.Manage),

        // Moving a Mimir off the chart's MinIO only rewrites its values, but the apply that
        // follows deletes MinIO's volume and every block on it. The decision is taken here, so
        // this is where the top level is asked for.
        new(Detail, "MoveMimirOffMinio", TenantFeature.Clusters, AccessLevel.Manage),

        // The copy that can come before that move. Starting it adds a store and a copier to the
        // cluster at the next apply and decides how the component's storage is laid out;
        // stopping it takes them away again. Both are asked at the level of the move they lead to.
        new(Detail, "StartMimirCopy", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "StopMimirCopy", TenantFeature.Clusters, AccessLevel.Manage),

        // Changing an installed component's configuration and applying it is running the cluster:
        // Edit. Two kinds of apply cannot be taken back the same way and take the top level: an
        // upgrade across a major version, and one that takes a workload to zero replicas because
        // its volume cannot be rolled in place (accepting the downtime). Saving a chart version a
        // major version ahead is the first half of such an upgrade, so it asks the same.
        new(Detail, "SaveConfiguration", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "SaveConfiguration", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "UpgradeComponent", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "RunUpgradeAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "RunUpgradeAsync", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "ApplyWithDowntimeAsync", TenantFeature.Clusters, AccessLevel.Manage),
        new(Detail, "SaveAndApply", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "RepairCertManagerGatewayApi", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "ClearError", TenantFeature.Clusters, AccessLevel.Edit),

        // Adopting what a scan found only starts tracking a release or manifest that is already
        // running; nothing on the cluster changes.
        new(Detail, "ImportSingleRelease", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "ImportAllDiscovered", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "ImportSingleManifest", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "ImportAllManifests", TenantFeature.Clusters, AccessLevel.Edit),

        // Exposing an installed component on a hostname, and tuning or removing that route, is
        // configuration of something that already exists.
        new(Detail, "AddRoute", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "DeleteRoute", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "SaveRouteTimeout", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "SaveRouteAffinityMode", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "SaveRouteAffinityKey", TenantFeature.Clusters, AccessLevel.Edit),
        new(Detail, "SaveRouteAffinityTtl", TenantFeature.Clusters, AccessLevel.Edit),

        // Capturing a blueprint from the cluster brings a blueprint into being: Lifecycle's top level.
        new(Detail, "CreateBlueprintFromCluster", TenantFeature.Lifecycle, AccessLevel.Manage),

        // A component's own secrets are vault secrets, so they are the Secrets permission's, as on
        // the Vault page: Edit to add one, change its Kubernetes sync or sync it now; Manage to
        // delete one for good. The sync switch hands its work to a task it does not wait for, so
        // it asks before it does.
        new(Detail, "AddSecret", TenantFeature.Secrets, AccessLevel.Edit),
        new(Detail, "DeleteSecret", TenantFeature.Secrets, AccessLevel.Manage),
        new(Detail, "ToggleSecretSync", TenantFeature.Secrets, AccessLevel.Edit),
        new(Detail, "DisableSync", TenantFeature.Secrets, AccessLevel.Edit),
        new(Detail, "SaveSync", TenantFeature.Secrets, AccessLevel.Edit),
        new(Detail, "SyncSecretsToCluster", TenantFeature.Secrets, AccessLevel.Edit),

        // ── Nodes ──
        //
        // Cordoning, draining, labelling and tainting a node, and keeping its server record, are
        // day-to-day operation of an existing cluster: disruptive, but undone the same way. Removing
        // a server record takes it away, which this page holds at the top level.
        new(Nodes, "CordonAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "UncordonAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "DrainConfirmedAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "SetLabelAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "AddTaintAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "RemoveTaintAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "SaveServerAsync", TenantFeature.Clusters, AccessLevel.Edit),
        new(Nodes, "DeleteServerAsync", TenantFeature.Clusters, AccessLevel.Manage),

        // ── Bootstrap ──
        //
        // Bootstrapping installs every component and service of a blueprint onto the cluster: an
        // install, so the top level. Retrying or cancelling a run that was already started is
        // operating it.
        new(Bootstrap, "StartBootstrap", TenantFeature.Clusters, AccessLevel.Manage),
        new(Bootstrap, "Resume", TenantFeature.Clusters, AccessLevel.Edit),
        new(Bootstrap, "Cancel", TenantFeature.Clusters, AccessLevel.Edit),

        // ── CA trust ──
        //
        // Trust bundles hand public CA certificates (never keys) to the cluster's namespaces.
        // Creating, filling, applying and removing them is managing the cluster's trust: Edit.
        new(CaTrust, "CreateBundle", TenantFeature.Clusters, AccessLevel.Edit),
        new(CaTrust, "AddSource", TenantFeature.Clusters, AccessLevel.Edit),
        new(CaTrust, "RemoveSource", TenantFeature.Clusters, AccessLevel.Edit),
        new(CaTrust, "ApplyBundle", TenantFeature.Clusters, AccessLevel.Edit),
        new(CaTrust, "DeleteBundle", TenantFeature.Clusters, AccessLevel.Edit),

        // The client CA anchors under it are tenant-wide (every app route can require one for
        // mTLS), so they are Governance's whatever cluster they are shown under. An anchor comes
        // into being and goes away at the top level — a route relying on a removed anchor loses its
        // client authentication; the CAs inside an anchor are its configuration.
        new(ClientCa, "AddAnchor", TenantFeature.Governance, AccessLevel.Manage),
        new(ClientCa, "DeleteAnchor", TenantFeature.Governance, AccessLevel.Manage),
        new(ClientCa, "AddCertificate", TenantFeature.Governance, AccessLevel.Edit),
        new(ClientCa, "RemoveCertificate", TenantFeature.Governance, AccessLevel.Edit),

        // ── Headscale VPN ──
        //
        // Everything on the tab runs an existing headscale: its public route, its API key, its
        // users, pre-auth keys, nodes, routes, ACL and subnet router. All VPN: Edit. Opening the
        // tab used to create the public route for anyone who looked; now it does so only for
        // someone who could have pressed the button (silently, as nobody asked).
        new(Headscale, "OnInitializedAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "CreateExternalRouteAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "GenerateApiKeyAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "RegenerateApiKeyAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "SaveManualApiKeyAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "SwitchToPassthroughAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "DeployRouterAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "RemoveRouterAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "CreateUserAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "ConfirmDeleteUserAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "CreatePreAuthKeyAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "ConfirmExpireKeyAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "ConfirmDeleteNodeAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "ToggleRouteAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "ApproveAllRoutesAsync", TenantFeature.VPN, AccessLevel.Edit),
        new(Headscale, "SavePolicyAsync", TenantFeature.VPN, AccessLevel.Edit),

        // ── Kyverno policies ──
        //
        // The policies are the environment's, even when the tab is opened from one cluster: every
        // change reaches every app namespace in it. Switching built-in policies, their mode and
        // their settings, adopting live ones and applying them is Governance: Edit. A custom policy
        // is arbitrary YAML that can block every workload, so adding or deleting one is the top level.
        new(Kyverno, "TogglePolicy", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "SetMode", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "SaveSignatureConfig", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "AddRegistry", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "RemoveRegistry", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "AddLabel", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "RemoveLabel", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "ApplyToAllNamespaces", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "DetectApplied", TenantFeature.Governance, AccessLevel.Edit),
        new(Kyverno, "AddCustom", TenantFeature.Governance, AccessLevel.Manage),
        new(Kyverno, "DeleteCustom", TenantFeature.Governance, AccessLevel.Manage),

        // ── Monitoring tab ──
        //
        // Silencing an alert, or ending a silence early, changes what fires, which is Alerting's
        // day-to-day work wherever it is done from. Applying the scrape monitors rewrites the cluster's ServiceMonitors and
        // PodMonitors: Monitoring's configuration, the same answer on every panel that offers it.
        new(Alerts, "SubmitSilence", TenantFeature.Alerting, AccessLevel.Edit),
        new(Alerts, "ExpireSilence", TenantFeature.Alerting, AccessLevel.Edit),
        new(Monitors, "ApplyAsync", TenantFeature.Monitoring, AccessLevel.Edit),

        // ── Networking (site-to-site tunnels and the cluster mesh) ──
        //
        // A tunnel is VPN's top-level thing: creating or deleting one is the top level. Adding a
        // remote site, rotating its pre-shared key and syncing the gateway's config run a tunnel
        // that exists.
        new(Networking, "CreateTunnel", TenantFeature.VPN, AccessLevel.Manage),
        new(Networking, "DeleteTunnel", TenantFeature.VPN, AccessLevel.Manage),
        new(Networking, "AddRemoteEndpoint", TenantFeature.VPN, AccessLevel.Edit),
        new(Networking, "RotatePsk", TenantFeature.VPN, AccessLevel.Edit),
        new(Networking, "SyncConfig", TenantFeature.VPN, AccessLevel.Edit),
    ];

    /// <summary>
    /// Handlers that change nothing but bring a secret (or something only the writer needs) into
    /// the page. They ask before the value is loaded into the component, not only before it is
    /// unmasked: a Blazor component's state is the server's, and what is in it can be rendered.
    /// </summary>
    private static readonly GuardedWrite[] Reveals =
    [
        // Revealing the headscale API key or a pre-auth key shows a credential.
        new(Headscale, "ToggleReveal", TenantFeature.Secrets, AccessLevel.View),

        // The pre-auth key list is loaded for everyone with VPN: View, and each key is a credential
        // that lets a machine join the mesh. Without Secrets: View the keys are blanked before the
        // list reaches the component, so the page holds who, when and whether, but never the key.
        new(Headscale, "LoadPreAuthKeysAsync", TenantFeature.Secrets, AccessLevel.View),

        // A component's secrets sub-tab lists its vault secrets: the vault's to show.
        new(Detail, "ShowSecrets", TenantFeature.Secrets, AccessLevel.View),

        // The config form fills its secret-backed fields from the vault; without Secrets: View they
        // are not loaded, are shown as hidden, and are never written back on save.
        new(Detail, "LoadComponentDetailAsync", TenantFeature.Secrets, AccessLevel.View),

        // The add-from-catalog form mints a telemetry ingest token into its fields. It exists only
        // to register a component, so it opens at the same level.
        new(Detail, "SelectCatalogEntry", TenantFeature.Clusters, AccessLevel.Manage),

        // The bootstrap review shows each step's parameters, passwords included, in plain inputs.
        // It exists only to start a bootstrap, so it opens at the same level.
        new(Bootstrap, "OnPickBlueprint", TenantFeature.Clusters, AccessLevel.Manage),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        new(Networking, "LoadAsync",
            "VpnService.ReconcileGatewayLinksAsync only records, in EntKube's own database, which installed " +
            "strongswan/submariner component of this tenant backs a tunnel endpoint (ComponentId and Status); " +
            "it touches nothing on any cluster and changes no setting, so a viewer's page shows the truth"),
        new(Detail, "ScanClusterComponents",
            "ComponentScanService.ScanHelmReleasesAsync and ScanManifestComponentsAsync list the Helm releases and " +
            "known manifests on the cluster and mark which are already tracked; adopting one is ImportSingleRelease"),
        new(Detail, "ShowRouteYaml",
            "ExternalRouteService.GenerateFullManifestYamlAsync renders the HTTPRoute the route would apply as text " +
            "for a preview; it applies and stores nothing"),
        new(Detail, "IsMimirOnChartMinio",
            "MimirService.RunsOnChartMinio is a static function of the Helm values text the page already holds " +
            "(is minio.enabled anything but false); it reaches no database, vault or cluster. Acting on the " +
            "answer is MoveMimirOffMinio, which asks for Manage"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Every_secret_is_asked_for_before_it_is_loaded() => WriteGuardSource.AssertGuarded(Reveals);

    [Fact]
    public void Nothing_on_the_cluster_page_writes_without_asking_first() =>
        WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    // ───────────────────────────── Writes on a read path ─────────────────────────────

    private static WriteGuardSource.Method MethodOf(string file, string name) =>
        WriteGuardSource.Methods(WriteGuardSource.Read(file)).Single(m => m.Name == name);

    [Fact]
    public void Opening_a_components_secrets_does_not_set_up_the_tenants_vault()
    {
        // Looking at a component's secrets used to create the tenant's vault when it had none —
        // a Manage-level act (Secrets) performed by a click on a sub-tab. Setting up the vault is
        // the Vault page's, at the top level.
        MethodOf(Detail, "ShowSecrets").Body.Should().NotContain("InitializeVaultAsync");
    }

    [Fact]
    public void The_headscale_api_key_is_held_only_once_someone_allowed_to_see_it_asks()
    {
        string source = WriteGuardSource.Read(Headscale);
        IReadOnlyList<WriteGuardSource.Method> methods = WriteGuardSource.Methods(source);

        // The tab used to load the full key into a field on every load, for every VPN viewer, and
        // only the markup masked it. Now the operations fetch it for the call they make and keep
        // nothing; the one field that holds it is filled by a method that asks Secrets: View first.
        source.Should().NotMatchRegex(@"private\s+string\?\s+apiKey\s*;",
            "no field should hold the API key for everyone who opens the tab");

        List<WriteGuardSource.Method> holders = [.. methods.Where(m => Regex.IsMatch(m.Body, @"revealedApiKey\s*=\s*await"))];
        holders.Should().NotBeEmpty("revealing the key is how the one field that holds it is filled");

        foreach (WriteGuardSource.Method holder in holders)
        {
            holder.Body.Should().MatchRegex(
                @"PermissionGuard\s*\.\s*Refuses\s*\([^;]*TenantFeature\.Secrets\s*,\s*AccessLevel\.View[\s\S]*revealedApiKey\s*=\s*await",
                $"{holder.Name} fills the key only after asking for Secrets: View");
        }

        // The helper every operation uses hands the key on and keeps nothing.
        MethodOf(Headscale, "ApiKeyAsync").Body.TrimStart().Should().StartWith("=>",
            "the helper is a single expression that returns the vault's answer and stores nothing");
    }

    [Fact]
    public void A_save_never_writes_a_secret_field_the_form_did_not_load()
    {
        // Without Secrets: View the config form's vault-backed fields are not loaded, but they used
        // to keep the catalog default InitEditFormFields gave them, and the save wrote every
        // non-empty one to the vault — replacing the stored secrets with defaults. The form now
        // remembers which it did not load (SecretFormFieldsTests holds the rule itself); these pin
        // that the page asks it: the load fills the set, blanks those fields, the vault write
        // consults it, and the per-component save steps are handed the form without them.
        string load = MethodOf(Detail, "LoadComponentDetailAsync").Body;
        load.Should().MatchRegex(@"secretFieldsNotLoaded\s*=\s*SecretFormFields\.NotLoaded\(");
        load.Should().MatchRegex(@"foreach\s*\(\s*string\s+\w+\s+in\s+secretFieldsNotLoaded\s*\)[\s\S]*editFormFieldValues\[\w+\]\s*=\s*""""");

        MethodOf(Detail, "SaveSecretFieldsToVault").Body.Should().MatchRegex(
            @"SecretFormFields\.ShouldWrite\([^;]*secretFieldsNotLoaded\s*\)[\s\S]*SetComponentSecretAsync");

        string save = MethodOf(Detail, "SaveConfiguration").Body;
        save.Should().MatchRegex(@"SecretFormFields\.Savable\(\s*editFormFieldValues\s*,\s*secretFieldsNotLoaded\s*\)");
        save.Should().NotMatchRegex(@"Save\w+ConfigIfNeeded\(\s*componentId\s*,\s*editFormFieldValues\b",
            "every per-component save step is handed the form without the secrets it did not load");
    }

    [Fact]
    public void A_save_never_writes_a_password_default_over_the_stored_password()
    {
        // Pre-existing on main, and for everyone: InitEditFormFields starts every field at its
        // catalog default, and the vault load skips passwords (secrets are not echoed back). So a
        // vault-backed password with a default — Grafana's "admin" — still held it at save time,
        // and SaveSecretFieldsToVault wrote it over the real password. Right after the defaults
        // are set, the load now asks which passwords are already stored (SecretFormFieldsTests
        // holds the rule) and blanks those; an empty secret field keeps the stored value. One with
        // nothing stored keeps its default, so a first save still creates it.
        string load = MethodOf(Detail, "LoadComponentDetailAsync").Body;

        load.Should().MatchRegex(
            @"InitEditFormFields\(\s*comp\s*\)\s*;[\s\S]*?GetComponentSecretsAsync\([\s\S]*?storedPasswordsBlanked\s*=\s*SecretFormFields\.StoredPasswords\([\s\S]*?foreach\s*\(\s*string\s+\w+\s+in\s+storedPasswordsBlanked\s*\)\s*\{\s*editFormFieldValues\[\w+\]\s*=\s*""""",
            "every stored password is emptied before the form is shown or saved");
    }

    [Fact]
    public void A_stored_password_that_opens_empty_says_it_is_kept()
    {
        // Emptying a stored password keeps it safe from its default, but an empty box with no hint
        // reads as "there is no password". The page remembers which passwords it emptied, starting
        // afresh for every component it opens, and the edit form's password box says the stored
        // one is kept when it is left blank.
        string load = MethodOf(Detail, "LoadComponentDetailAsync").Body;

        load.Should().MatchRegex(@"storedPasswordsBlanked\s*=\s*new\s+HashSet<string>\(\s*\)\s*;[\s\S]*?GetComponentSecretsAsync\(",
            "a component with no stored password must not inherit the previous component's hints");

        WriteGuardSource.Read(Detail).Should().MatchRegex(
            @"placeholder=""@\(\s*storedPasswordsBlanked\.Contains\(\s*field\.Key\s*\)\s*\?\s*""Stored — leave blank to keep""\s*:\s*field\.Placeholder\s*\)""\s*value=""@GetEditFormFieldValue\(field\.Key\)""",
            "the edit form's password box names the stored password it keeps");
    }

    [Theory]
    [InlineData("SaveRouteTimeout")]
    [InlineData("SaveRouteAffinityMode")]
    [InlineData("SaveRouteAffinityKey")]
    [InlineData("SaveRouteAffinityTtl")]
    public void A_route_setting_that_saves_as_it_changes_is_disabled_below_its_level(string handler)
    {
        // These controls show the stored value one way and save on change. When the handler
        // refuses, nothing re-renders, so the browser would keep showing the value that was typed
        // as if it had been saved. Below Clusters: Edit the control is disabled instead.
        string source = WriteGuardSource.Read(Detail);

        source.Should().MatchRegex(
            $@"<(?:input|select)[^<]*disabled=""@\(!Can\(TenantFeature\.Clusters,\s*AccessLevel\.Edit\)\)""[^<]*{handler}\(",
            $"the control that calls {handler} is disabled for someone who cannot change the route");
    }

    [Fact]
    public void The_expose_button_is_disabled_below_its_level()
    {
        WriteGuardSource.Read(Detail).Should().MatchRegex(
            @"AddRoute\(comp\.Id\)""[^<]*disabled=""@\([^""]*!Can\(TenantFeature\.Clusters,\s*AccessLevel\.Edit\)\)""");
    }

    [Fact]
    public void Expiring_a_pre_auth_key_fetches_the_key_by_id_when_it_acts()
    {
        // The list the page holds has its keys blanked for anyone without Secrets: View, and
        // headscale expires a key by its value. So the expire handler must not trust the value it
        // remembered from the list: it lists the user's keys again, finds the one by its id, and
        // hands that value straight to headscale.
        string body = MethodOf(Headscale, "ConfirmExpireKeyAsync").Body;

        body.Should().NotContain("pendingExpireKey.Key",
            "the remembered entry's key is blank for someone who may run the VPN but not see its secrets");
        body.Should().MatchRegex(@"ListPreAuthKeysAsync[\s\S]*ExpirePreAuthKeyAsync",
            "the key is fetched by id at the moment it is expired");
    }

    // ───────────────────────────── Which applies take the top level ─────────────────────────────

    [Theory]
    [InlineData(true, "1.2.3", null)]        // downtime accepted: a workload is taken to zero replicas
    [InlineData(false, "1.2.3", "2.0.0")]    // across a major version
    [InlineData(false, "2.0.0", "1.9.0")]    // back across one
    public void An_apply_that_cannot_be_walked_back_takes_the_top_level(bool scalesDown, string? installed, string? target)
    {
        ComponentUpgradeRequest.TakesTopLevel(scalesDown, installed, target).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, "1.2.3", null)]       // a plain apply of the stored configuration
    [InlineData(false, "1.2.3", "1.4.0")]    // a minor move
    [InlineData(false, null, "2.0.0")]       // pinning an adopted release that recorded no version
    public void An_everyday_apply_does_not(bool scalesDown, string? installed, string? target)
    {
        ComponentUpgradeRequest.TakesTopLevel(scalesDown, installed, target).Should().BeFalse();
    }

    [Fact]
    public void The_cluster_page_asks_that_question_where_it_applies_and_saves()
    {
        // The ratchet sees that both levels are asked; it cannot see which branch is taken. So the
        // condition each branch hangs on is pinned here: the upgrade passes on whether it may scale
        // down, the save passes that it does not, and only the downtime button allows scaling down.
        MethodOf(Detail, "RunUpgradeAsync").Body.Should().MatchRegex(
            @"ComponentUpgradeRequest\.TakesTopLevel\(\s*allowScaleDown\s*,\s*comp\.HelmChartVersion\s*,\s*targetVersion\s*\)");
        MethodOf(Detail, "SaveConfiguration").Body.Should().MatchRegex(
            @"ComponentUpgradeRequest\.TakesTopLevel\(\s*false\s*,\s*comp\.HelmChartVersion\s*,\s*chartVersion\s*\)");
        MethodOf(Detail, "UpgradeComponent").Body.Should().MatchRegex(@"RunUpgradeAsync\([^;]*allowScaleDown:\s*false\s*\)")
            .And.NotMatchRegex(@"allowScaleDown:\s*true");
        MethodOf(Detail, "ApplyWithDowntimeAsync").Body.Should().MatchRegex(@"RunUpgradeAsync\([^;]*allowScaleDown:\s*true\s*\)");
    }
}
