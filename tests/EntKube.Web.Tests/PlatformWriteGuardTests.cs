using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The platform half of the tenant page — environments, clusters, cloud connections, the vault,
/// certificates, blueprints, upgrades and virtual machines — read for one promise: nothing on
/// these pages changes anything until it has asked whether this person's role may.
///
/// <para>A Blazor event reaches its handler whatever the page showed: a page left open while
/// someone's role was lowered, or an event sent by hand, arrives all the same. So the question is
/// asked in the handler, and hiding a button is only a courtesy. This table is where each write's
/// level was decided, so that it is a decision and not whatever the person writing the guard
/// happened to type.</para>
/// </summary>
public class PlatformWriteGuardTests
{
    private static readonly string[] Components =
    [
        "Tenants/EnvironmentTab.razor",
        "Tenants/EnvironmentUnregisterConfirm.razor",
        "Tenants/ClustersTab.razor",
        "Tenants/RegisterExistingCluster.razor",
        "Tenants/NewClusterWizard.razor",
        "Tenants/CloudConnectionsPanel.razor",
        "Tenants/VaultTab.razor",
        "Tenants/CertificatesTab.razor",
        "Tenants/SecretExpiryTab.razor",
        "Tenants/BlueprintsTab.razor",
        "Tenants/BlueprintRolloutPanel.razor",
        "Tenants/UpgradesTab.razor",
        "Tenants/VirtualMachinesTab.razor",
        "Tenants/VmConsole.razor",
        "Shared/KubeconfigPicker.razor",
        "Tenants/ProvisioningConfigForm.razor",
    ];

    private static readonly GuardedWrite[] Writes =
    [
        // ── Environments ──
        // An environment is a top-level thing of its permission: adding one brings it into being and
        // unregistering one makes EntKube forget it, with each app's settings for it. The tree's own
        // "add environment" already asks for the top level; this tab asks the same. The unregister
        // happens in its confirmation, which works out first what goes with it; removing the
        // secrets bound to the environment, which the confirmation offers, is the secrets' top
        // level as well.
        new("Tenants/EnvironmentTab.razor", "Create", TenantFeature.Environments, AccessLevel.Manage),
        new("Tenants/EnvironmentUnregisterConfirm.razor", "UnregisterAsync", TenantFeature.Environments, AccessLevel.Manage),
        new("Tenants/EnvironmentUnregisterConfirm.razor", "UnregisterAsync", TenantFeature.Secrets, AccessLevel.Manage),

        // ── Bringing a cluster into being, from whichever page offers it ──
        // Registering a cluster (and storing its admin kubeconfig in the vault) or provisioning a new
        // one on OpenStack creates a top-level cluster, so it takes Clusters at its top level — the
        // same answer on the environment page, the one form the clusters list and the new-cluster wizard
        // share for registering, the wizard's own provisioning and a
        // blueprint. A blueprint's provisioning settings are saved first, which is the blueprint's
        // own Edit as well.
        new("Tenants/EnvironmentTab.razor", "CreateCluster", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/RegisterExistingCluster.razor", "RegisterAsync", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/NewClusterWizard.razor", "Launch", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/NewClusterWizard.razor", "BuildOnOwnMachinesAsync", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/BlueprintsTab.razor", "ProvisionAndBootstrap", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/BlueprintsTab.razor", "ProvisionAndBootstrap", TenantFeature.Lifecycle, AccessLevel.Edit),

        // ── Cloud connections ──
        // A cloud connection holds the OpenStack credentials clusters are provisioned with, and an
        // egress agent is the credential a remote relay enrols with: adding or deleting either is
        // the top level of Clusters, wherever the panel is shown (the Storage page too). Deploying
        // the relay for a connection that already exists is running it, so Edit.
        new("Tenants/CloudConnectionsPanel.razor", "SaveOpenStackConnection", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/CloudConnectionsPanel.razor", "DeleteOpenStackConnection", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/CloudConnectionsPanel.razor", "CreateEgressAgent", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/CloudConnectionsPanel.razor", "DeleteEgressAgent", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/CloudConnectionsPanel.razor", "DeployEgressRelay", TenantFeature.Clusters, AccessLevel.Edit),

        // ── The vault ──
        // Adding, changing, syncing, refreshing or rolling back a secret is day-to-day work on the
        // vault: Secrets at Edit. A secret's versions are kept, so a rollback can itself be undone.
        // Deleting a secret is permanent and initialising the vault creates the tenant's data key,
        // so those take the top level. Opening a certificate or OAuth client to edit it loads its
        // private key or client secret into the form, so it is refused to whoever could not save it.
        new("Tenants/VaultTab.razor", "InitializeVault", TenantFeature.Secrets, AccessLevel.Manage),
        new("Tenants/VaultTab.razor", "AddSecret", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "AddCertificate", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "AddOAuthClient", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "StartEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveCertEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveOAuthEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveScopeEdit", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "DeleteSecret", TenantFeature.Secrets, AccessLevel.Manage),
        new("Tenants/VaultTab.razor", "RefreshFromCluster", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "ToggleSync", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveSync", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SyncAllAppSecrets", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "RollbackToVersion", TenantFeature.Secrets, AccessLevel.Edit),

        // A cluster's kubeconfig is its admin credential. Seeing it is cluster administration, not
        // just reading the vault, so it also takes Clusters: Edit; replacing it repoints how
        // EntKube reaches the cluster, so it takes both the vault's Edit and the cluster's.
        new("Tenants/VaultTab.razor", "RevealKubeconfig", TenantFeature.Clusters, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveKubeconfigUpdate", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/VaultTab.razor", "SaveKubeconfigUpdate", TenantFeature.Clusters, AccessLevel.Edit),

        // ── Certificates ──
        // Adding, replacing or delivering a certificate is Secrets at Edit, as is removing one of
        // its delivery targets (it can be added again). Deleting the certificate itself is
        // permanent and also clears its copies from live namespaces: the top level.
        new("Tenants/CertificatesTab.razor", "AddCertificate", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/CertificatesTab.razor", "StartEditCert", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/CertificatesTab.razor", "SaveEditCert", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/CertificatesTab.razor", "DeleteCertificate", TenantFeature.Secrets, AccessLevel.Manage),
        new("Tenants/CertificatesTab.razor", "AddTarget", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/CertificatesTab.razor", "ApplyTarget", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/CertificatesTab.razor", "DeleteTarget", TenantFeature.Secrets, AccessLevel.Edit),

        // ── Secret expiry ──
        // Turning expiry notices on or off and sending one now are part of looking after secrets.
        new("Tenants/SecretExpiryTab.razor", "SaveConfigAsync", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/SecretExpiryTab.razor", "SendNowAsync", TenantFeature.Secrets, AccessLevel.Edit),

        // ── Blueprints ──
        // A blueprint is the top-level thing of Lifecycle: creating or deleting one takes Manage.
        // Its steps, variables and provisioning settings are its configuration: Edit. A step can
        // hold a password parameter, and opening it to edit writes that password into the page, so
        // it also asks Secrets: View when the step has one.
        new("Tenants/BlueprintsTab.razor", "CreateBlueprint", TenantFeature.Lifecycle, AccessLevel.Manage),
        new("Tenants/BlueprintsTab.razor", "DeleteBlueprint", TenantFeature.Lifecycle, AccessLevel.Manage),
        new("Tenants/BlueprintsTab.razor", "SaveProvisioning", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "SaveVariable", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "DeleteVariable", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "SetVariableValue", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "SaveStep", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "MoveStep", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "DeleteStep", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "StartEditStep", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/BlueprintsTab.razor", "StartEditStep", TenantFeature.Secrets, AccessLevel.View),

        // Pushing a blueprint to the clusters built from it runs a full bootstrap update on each
        // one: it installs every component the cluster is missing and provisions every CNPG, Redis
        // and RabbitMQ cluster the blueprint names that is not there yet. It brings things into
        // being on clusters, so starting a rollout, and promoting (or retrying) the next cluster,
        // take the clusters' top level (what starting a bootstrap asks) and the blueprint's
        // (Lifecycle) too. Cancelling only stops it before the next cluster.
        new("Tenants/BlueprintRolloutPanel.razor", "StartRollout", TenantFeature.Lifecycle, AccessLevel.Manage),
        new("Tenants/BlueprintRolloutPanel.razor", "StartRollout", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/BlueprintRolloutPanel.razor", "PromoteNext", TenantFeature.Lifecycle, AccessLevel.Manage),
        new("Tenants/BlueprintRolloutPanel.razor", "PromoteNext", TenantFeature.Clusters, AccessLevel.Manage),
        new("Tenants/BlueprintRolloutPanel.razor", "Cancel", TenantFeature.Lifecycle, AccessLevel.Edit),

        // ── Upgrades ──
        // Upgrading an installed component is operation: Edit. An upgrade that takes workloads
        // offline (the volume check found them, or could not look) or crosses a major version is
        // the kind that cannot quietly be undone: Manage.
        new("Tenants/UpgradesTab.razor", "BeginUpgrade", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/UpgradesTab.razor", "RunUpgradeAsync", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/UpgradesTab.razor", "RunUpgradeAsync", TenantFeature.Lifecycle, AccessLevel.Manage),

        // ── Virtual machines ──
        // Creating a VM, or deleting one with its disks, is the top level. Starting, stopping,
        // pausing, migrating, restarting and publishing or withdrawing its ports are operation.
        // The console's websocket already demands Edit, so the page does not open one below it.
        new("Tenants/VirtualMachinesTab.razor", "CreateAsync", TenantFeature.VirtualMachines, AccessLevel.Manage),
        new("Tenants/VirtualMachinesTab.razor", "DeleteAsync", TenantFeature.VirtualMachines, AccessLevel.Manage),
        new("Tenants/VirtualMachinesTab.razor", "ActAsync", TenantFeature.VirtualMachines, AccessLevel.Edit),
        new("Tenants/VirtualMachinesTab.razor", "PublishAsync", TenantFeature.VirtualMachines, AccessLevel.Edit),
        new("Tenants/VirtualMachinesTab.razor", "ApplyRouteAsync", TenantFeature.VirtualMachines, AccessLevel.Edit),
        new("Tenants/VirtualMachinesTab.razor", "WithdrawRouteAsync", TenantFeature.VirtualMachines, AccessLevel.Edit),
        new("Tenants/VirtualMachinesTab.razor", "OpenConsole", TenantFeature.VirtualMachines, AccessLevel.Edit),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        new("Tenants/CloudConnectionsPanel.razor", "TestOpenStackConnection",
            "StorageService.TestOpenStackConnectionAsync reads the connection and its password and authenticates against Keystone; it saves nothing and returns a message"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    [Fact]
    public void The_rollout_panel_says_a_push_installs_what_is_missing()
    {
        // The panel used to say a push only upgraded components in place. It does more: the
        // bootstrap update on each cluster installs every missing component and provisions every
        // missing CNPG, Redis and RabbitMQ instance, which is why starting one takes Manage. The
        // person about to press the button should read what it will do.
        string source = WriteGuardSource.Read("Tenants/BlueprintRolloutPanel.razor");

        source.Should().NotContain("upgraded in place",
            "a push does not only upgrade; it installs what the cluster is missing");
        source.Should().MatchRegex(@"[Mm]issing components are installed",
            "the copy names the installs a push performs");
        source.Should().MatchRegex(@"missing CNPG/Redis/RabbitMQ instances (are )?provisioned",
            "the copy names the instances a push provisions");
    }
}
