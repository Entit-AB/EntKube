using System.Text.RegularExpressions;
using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The parts of an application's page: its header (rename, link, unregister, delete), its
/// governance, connectivity and mTLS, autoscaling, hostnames and ports, VPN exposure, knowledge,
/// the import wizard — and the tenant's drift, rollout and supply-chain sections.
///
/// <para>Every write here asks the person's role first, in the handler, because a Blazor event
/// reaches the server whatever the page showed. This class holds the whole area to that: each
/// write asks for the permission and level decided below, nothing in these pages writes without
/// asking, and the customer portal — whose people are customers, not tenant members, and carry a
/// portal role instead of permissions — is held to its own role rule where it reaches the same
/// components.</para>
/// </summary>
public class AppPartsWriteGuardTests
{
    private static readonly string[] Components =
    [
        "Tenants/AppDetail.razor",
        "Tenants/GovernanceTab.razor",
        "Tenants/ConnectivityTab.razor",
        "Tenants/MeshMtlsPanel.razor",
        "Tenants/OutboundMtlsPanel.razor",
        "Tenants/KedaTab.razor",
        "Tenants/AppExternalAccessPanel.razor",
        "Tenants/AppL4RoutesPanel.razor",
        "Tenants/TailscaleVpnTab.razor",
        "Tenants/ImportDeploymentWizard.razor",
        "Tenants/AppKnowledgePanel.razor",
        "Tenants/DriftTab.razor",
        "Tenants/RolloutsTab.razor",
        "Tenants/SupplyChainTab.razor",
        "Portal/AppGovernancePanel.razor",
        "Tenants/AppWorkloadMetricsPanel.razor",
    ];

    private static readonly GuardedWrite[] Writes =
    [
        // ── The application's header ──
        // Renaming changes an existing app; linking it to an environment adds it there. Both are
        // day-to-day changes to the app, so Edit.
        new("Tenants/AppDetail.razor", "SaveRename", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppDetail.razor", "OnRenameKeyDown", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppDetail.razor", "ToggleEnvironment", TenantFeature.Apps, AccessLevel.Edit),

        // Unlinking deletes the app's place in that environment, and with it the environment's
        // locked namespace; unregistering takes the app away from EntKube. Both are the app's
        // top level. ToggleEnvironment asks Edit or Manage depending on which way it goes.
        new("Tenants/AppDetail.razor", "ToggleEnvironment", TenantFeature.Apps, AccessLevel.Manage),
        new("Tenants/AppDetail.razor", "UnregisterApp", TenantFeature.Apps, AccessLevel.Manage),

        // Deleting from the cluster destroys the app's workloads as well as the app: the top
        // level of both the app and its deployments.
        new("Tenants/AppDetail.razor", "DeleteAppFromCluster", TenantFeature.Apps, AccessLevel.Manage),
        new("Tenants/AppDetail.razor", "DeleteAppFromCluster", TenantFeature.Deployments, AccessLevel.Manage),

        // ── Governance ──
        // Namespace, quota, RBAC, network policies and the services an app may use are how one
        // app is governed in one environment. Changing and applying any of it is Governance: Edit;
        // nothing here creates or destroys a top-level thing of the permission.
        new("Tenants/GovernanceTab.razor", "ApplyToEnvironmentClusters", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DoCopyFrom", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "SaveNamespace", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "ClearNamespace", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "CreateNamespaceOnCluster", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "CreateNamespaceEverywhere", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "SaveQuota", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteQuota", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddNetworkPolicy", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteNetworkPolicy", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "SaveRbac", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteRbac", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddPreset", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddRbacRule", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteRbacRule", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddAllowedDatabase", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteAllowedDatabase", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddAllowedCache", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteAllowedCache", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "AddAllowedStorage", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/GovernanceTab.razor", "DeleteAllowedStorage", TenantFeature.Governance, AccessLevel.Edit),

        // ── Connectivity and mesh mTLS ──
        // Who may call the app, which internet hosts it may reach, and whether callers must prove
        // their identity are governance of the app: Edit to declare, remove and apply them.
        new("Tenants/ConnectivityTab.razor", "AddRule", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/ConnectivityTab.razor", "DeleteRule", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/ConnectivityTab.razor", "AddDep", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/ConnectivityTab.razor", "DeleteDep", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/ConnectivityTab.razor", "ApplyPolicies", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/MeshMtlsPanel.razor", "SetMode", TenantFeature.Governance, AccessLevel.Edit),

        // ── Outbound client certificates ──
        // Binding a tenant certificate to the app, and applying it, places that certificate AND
        // ITS PRIVATE KEY in a Secret in the app's namespace: governance of the app, and a write
        // of a secret, so both Governance: Edit and Secrets: Edit. Removing the binding leaves the
        // Secret where it is, so it is governance alone.
        new("Tenants/OutboundMtlsPanel.razor", "AddCredential", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/OutboundMtlsPanel.razor", "AddCredential", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/OutboundMtlsPanel.razor", "Apply", TenantFeature.Governance, AccessLevel.Edit),
        new("Tenants/OutboundMtlsPanel.razor", "Apply", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/OutboundMtlsPanel.razor", "Delete", TenantFeature.Governance, AccessLevel.Edit),

        // ── Autoscaling ──
        // Autoscalers are how an existing deployment is scaled: adding, changing, deleting and
        // applying them is Deployments: Edit.
        new("Tenants/KedaTab.razor", "Save", TenantFeature.Deployments, AccessLevel.Edit),
        new("Tenants/KedaTab.razor", "DeleteScaler", TenantFeature.Deployments, AccessLevel.Edit),
        new("Tenants/KedaTab.razor", "ApplyToClusters", TenantFeature.Deployments, AccessLevel.Edit),

        // ── Hostnames, paths and ports ──
        // The routes that publish an existing app: adding, changing, removing and applying them
        // is Apps: Edit. Removing a hostname takes its HTTPRoutes off the cluster but destroys no
        // data, so it stays at Edit.
        new("Tenants/AppExternalAccessPanel.razor", "AddRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "ToggleRouteEnabled", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "ToggleRouteManagement", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "DeleteRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "AddDeploymentRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "DeleteDeploymentRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrTimeout", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrAffinityMode", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrAffinityKey", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrAffinityTtl", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrCanaryService", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "SaveDrCanaryWeight", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppExternalAccessPanel.razor", "ApplyRouteToCluster", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppL4RoutesPanel.razor", "AddRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppL4RoutesPanel.razor", "ApplyRoute", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppL4RoutesPanel.razor", "DeleteRoute", TenantFeature.Apps, AccessLevel.Edit),

        // ── VPN (Tailscale) ──
        // Exposing a Service on the tailnet, or taking it off, is running the VPN: Edit. An L7
        // ingress is a new thing on the tailnet in its own right, so creating and deleting one is
        // the VPN's top level.
        new("Tenants/TailscaleVpnTab.razor", "ConfirmExposeAsync", TenantFeature.VPN, AccessLevel.Edit),
        new("Tenants/TailscaleVpnTab.razor", "UnexposeAsync", TenantFeature.VPN, AccessLevel.Edit),
        new("Tenants/TailscaleVpnTab.razor", "CreateIngressAsync", TenantFeature.VPN, AccessLevel.Manage),
        new("Tenants/TailscaleVpnTab.razor", "DeleteIngressConfirmedAsync", TenantFeature.VPN, AccessLevel.Manage),

        // ── Importing a running workload ──
        // The import brings a deployment into being (Deployments: Manage) and writes the Secrets
        // it found into the vault (Secrets: Edit). Adopting a Postgres database binds it
        // (Databases: Edit); registering the instance it lives on brings a database server into
        // EntKube (Databases: Manage).
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.Deployments, AccessLevel.Manage),
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.Secrets, AccessLevel.Edit),
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.Databases, AccessLevel.Edit),
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.Databases, AccessLevel.Manage),

        // An image-pull secret chosen for import becomes a new registry credential, with a pull
        // secret pushed from it into the namespace: adding a registry credential is the container
        // registry's top level, as it is in the registries panel. An HTTPRoute chosen for import
        // becomes one of the app's hostnames, which is changing the app's routes: Apps: Edit.
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.ContainerRegistry, AccessLevel.Manage),
        new("Tenants/ImportDeploymentWizard.razor", "RunImport", TenantFeature.Apps, AccessLevel.Edit),

        // The scan writes nothing, but it reads the namespaces' Secrets and holds their decoded
        // values in the page for the import. Only somebody who may import, and may see secret
        // values, has it read them.
        new("Tenants/ImportDeploymentWizard.razor", "Scan", TenantFeature.Deployments, AccessLevel.Manage),
        new("Tenants/ImportDeploymentWizard.razor", "Scan", TenantFeature.Secrets, AccessLevel.View),

        // ── What we know about the app ──
        // Its written sections are knowledge-base answers: Edit to write, confirm and restore
        // them, Manage to delete one. Its classification, dependencies and end-of-life notices
        // are recorded about the app itself: Apps: Edit.
        new("Tenants/AppKnowledgePanel.razor", "SaveSectionAsync", TenantFeature.KnowledgeBase, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "MarkReviewedAsync", TenantFeature.KnowledgeBase, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "RestoreAsync", TenantFeature.KnowledgeBase, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "DeleteSectionAsync", TenantFeature.KnowledgeBase, AccessLevel.Manage),
        new("Tenants/AppKnowledgePanel.razor", "SaveProfileAsync", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "SaveDependencyAsync", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "DeleteDependencyAsync", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "SaveNoticeAsync", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "RecordNoticeAsync", TenantFeature.Apps, AccessLevel.Edit),
        new("Tenants/AppKnowledgePanel.razor", "RecordUpgradedAsync", TenantFeature.Apps, AccessLevel.Edit),

        // ── Drift and rollouts ──
        // Resolving drift is the Lifecycle section's work — and it changes a deployment, either on
        // the cluster (converge re-applies the stored manifests over somebody's change) or in
        // EntKube (adoption overwrites the stored manifests with the live state). So both also
        // need what changing a deployment needs anywhere else: Deployments: Edit.
        new("Tenants/DriftTab.razor", "ConvergeAsync", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/DriftTab.razor", "ConvergeAsync", TenantFeature.Deployments, AccessLevel.Edit),
        new("Tenants/DriftTab.razor", "ConfirmAdoptionAsync", TenantFeature.Lifecycle, AccessLevel.Edit),
        new("Tenants/DriftTab.razor", "ConfirmAdoptionAsync", TenantFeature.Deployments, AccessLevel.Edit),

        // A rollout watch policy decides what happens on a bad release, up to rolling it back.
        new("Tenants/RolloutsTab.razor", "SaveAsync", TenantFeature.Lifecycle, AccessLevel.Edit),
    ];

    private static readonly NotAWrite[] NotWrites =
    [
        new("Tenants/ConnectivityTab.razor", "GeneratePolicies",
            "GenerateNetworkPoliciesAsync builds the policy plans from the graph and returns them; it reads with AsNoTracking and saves nothing"),
        new("Tenants/KedaTab.razor", "Scan",
            "ScanEnvironmentAsync lists the HPAs, ScaledObjects and ScaledJobs live in the app's namespaces and compares them; it writes nothing"),
        new("Tenants/AppExternalAccessPanel.razor", "ShowYaml",
            "AppRouteService.GenerateManifestYaml is a static function that renders the HTTPRoute YAML as text for the preview"),
        new("Tenants/DriftTab.razor", "RescanAsync",
            "publishes the fresh comparison to DriftScanCache, an in-memory dictionary the advisor reads; nothing is stored or applied"),
        new("Tenants/DriftTab.razor", "RefreshRowAsync",
            "replaces one deployment's row in DriftScanCache, the in-memory sweep result; nothing is stored or applied"),
        new("Tenants/AppKnowledgePanel.razor", "ShowSectionAsync",
            "opens a section: RevisionsAsync lists its history and MoveOfAsync looks up where it moved from (both AsNoTracking reads); it moves nothing"),
        new("Tenants/SupplyChainTab.razor", "RescanAsync",
            "publishes the fresh image inventory to SupplyChainScanCache, an in-memory dictionary the advisor reads; nothing is stored"),
    ];

    [Fact]
    public void Every_write_asks_for_its_permission_before_it_writes() => WriteGuardSource.AssertGuarded(Writes);

    [Fact]
    public void Nothing_in_these_pages_writes_without_asking_first() => WriteGuardSource.AssertComplete(Components, Writes, NotWrites);

    // ───────────────────────────── The customer portal ─────────────────────────────
    //
    // A customer reaches the connectivity tab (with its two mTLS panels) and an app's TCP/UDP
    // ports through the portal, where the page hands down no permissions but a portal role.
    // Network and mTLS rules are an Admin's; a Viewer or an Operator only looks. The ratchet
    // above cannot see a portal rule, so it is read here: each write asks
    // PortalRoleGuard.Refuses(AccessRole, CustomerAccessRole.X, ...) before it writes.
    //
    // Binding and applying an outbound client certificate are not in that table: they are
    // nobody's in the portal (see RefusedInThePortal below). Removing a binding stays an Admin's.

    private sealed record PortalWrite(string File, string Method, CustomerAccessRole Role);

    private static readonly PortalWrite[] PortalWrites =
    [
        new("Tenants/ConnectivityTab.razor", "AddRule", CustomerAccessRole.Admin),
        new("Tenants/ConnectivityTab.razor", "DeleteRule", CustomerAccessRole.Admin),
        new("Tenants/ConnectivityTab.razor", "AddDep", CustomerAccessRole.Admin),
        new("Tenants/ConnectivityTab.razor", "DeleteDep", CustomerAccessRole.Admin),
        new("Tenants/ConnectivityTab.razor", "ApplyPolicies", CustomerAccessRole.Admin),
        new("Tenants/MeshMtlsPanel.razor", "SetMode", CustomerAccessRole.Admin),
        new("Tenants/OutboundMtlsPanel.razor", "Delete", CustomerAccessRole.Admin),
        new("Tenants/AppL4RoutesPanel.razor", "AddRoute", CustomerAccessRole.Admin),
        new("Tenants/AppL4RoutesPanel.razor", "ApplyRoute", CustomerAccessRole.Admin),
        new("Tenants/AppL4RoutesPanel.razor", "DeleteRoute", CustomerAccessRole.Admin),
    ];

    // The realm a customer manages in the portal. It has no tenant permissions at all: every
    // write is decided by the portal role. Changing the realm — its users, clients, identity
    // providers, groups and organisations — is an Admin's. Resetting a user's password is the
    // day-to-day help an Operator gives. Seeing a client's secret, or minting a new one, is a
    // credential: Admin.
    private const string RealmPage = "Portal/PortalIdentityDetail.razor";

    private static readonly PortalWrite[] RealmWrites =
    [
        new(RealmPage, "AddUser", CustomerAccessRole.Admin),
        new(RealmPage, "DeleteUser", CustomerAccessRole.Admin),
        new(RealmPage, "SavePortalUserProfile", CustomerAccessRole.Admin),
        new(RealmPage, "SavePortalUserAttributes", CustomerAccessRole.Admin),
        new(RealmPage, "ResetPortalUserPassword", CustomerAccessRole.Operator),
        new(RealmPage, "AddIdp", CustomerAccessRole.Admin),
        new(RealmPage, "DeleteIdp", CustomerAccessRole.Admin),
        new(RealmPage, "AddGroup", CustomerAccessRole.Admin),
        new(RealmPage, "DeleteGroup", CustomerAccessRole.Admin),
        new(RealmPage, "AddOrg", CustomerAccessRole.Admin),
        new(RealmPage, "AddPortalClient", CustomerAccessRole.Admin),
        new(RealmPage, "SavePortalClientSettings", CustomerAccessRole.Admin),
        new(RealmPage, "DeletePortalClient", CustomerAccessRole.Admin),
        new(RealmPage, "RegeneratePortalSecret", CustomerAccessRole.Admin),
        new(RealmPage, "AddPortalMapper", CustomerAccessRole.Admin),
        new(RealmPage, "SavePortalMapperEdit", CustomerAccessRole.Admin),
        new(RealmPage, "DeletePortalMapper", CustomerAccessRole.Admin),

        // Not a write: opening the Secret tab loads the client's secret into the page.
        new(RealmPage, "SwitchPortalClientTab", CustomerAccessRole.Admin),
    ];

    [Fact]
    public void Every_portal_write_asks_for_its_portal_role_before_it_writes() =>
        PortalProblems(PortalWrites).Should().BeEmpty();

    // Some writes are not the customer's at any role. The outbound mTLS panel binds a certificate
    // from the TENANT's vault — every certificate the tenant holds, whichever customer it was
    // issued for — and applying it places that certificate and its private key in a Secret in the
    // customer's namespace. A customer's Admin cannot be trusted with other customers'
    // certificates, so in the portal these are refused outright: "if (IsPortalView) { ... return; }"
    // before the first write.
    private sealed record PortalRefusal(string File, string Method, string Why);

    private static readonly PortalRefusal[] RefusedInThePortal =
    [
        new("Tenants/OutboundMtlsPanel.razor", "AddCredential",
            "binds a certificate from the tenant's vault, which holds other customers' certificates too"),
        new("Tenants/OutboundMtlsPanel.razor", "Apply",
            "places a tenant certificate and its private key in a Secret in the customer's namespace"),
    ];

    [Fact]
    public void Writes_that_are_nobodys_in_the_portal_are_refused_there_before_they_write()
    {
        List<string> problems = [];
        Regex refusedOutright = new(@"if\s*\(\s*IsPortalView\s*\)\s*\{[^{}]*?\breturn\s*;");

        foreach (IGrouping<string, PortalRefusal> byFile in RefusedInThePortal.GroupBy(r => r.File))
        {
            string source = WriteGuardSource.Read(byFile.Key);
            IReadOnlyList<WriteGuardSource.Method> methods = WriteGuardSource.Methods(source);
            IReadOnlySet<string> injected = WriteGuardSource.InjectedNames(source);
            IReadOnlySet<string> writing = WriteGuardSource.WritingMethods(source, new HashSet<string>());

            foreach (PortalRefusal refusal in byFile)
            {
                List<WriteGuardSource.Method> named = [.. methods.Where(m => m.Name == refusal.Method)];

                if (named.Count == 0)
                {
                    problems.Add($"{refusal.File}: has no method {refusal.Method}");
                    continue;
                }

                foreach (WriteGuardSource.Method m in named)
                {
                    Match refused = refusedOutright.Match(m.Body);

                    if (!refused.Success || refused.Index > FirstWrite(m, injected, writing))
                    {
                        problems.Add($"{refusal.File}: {refusal.Method} {refusal.Why}, so the portal must refuse it before it writes");
                    }
                }
            }
        }

        problems.Should().BeEmpty();
    }

    [Fact]
    public void Every_realm_change_in_the_portal_asks_for_its_portal_role_before_it_writes() =>
        PortalProblems(RealmWrites).Should().BeEmpty();

    [Fact]
    public void Nothing_on_the_portal_realm_page_writes_without_a_portal_role_rule()
    {
        string source = WriteGuardSource.Read(RealmPage);
        IReadOnlySet<string> writing = WriteGuardSource.WritingMethods(source, new HashSet<string>());

        writing.Should().NotBeEmpty("the realm page writes to Keycloak, and the reading must see it");
        writing.Where(w => !RealmWrites.Any(r => r.Method == w)).Should().BeEmpty(
            "every realm write must have its portal role decided in the table above");
    }

    /// <summary>
    /// The portal writes that do not ask their role before they write, read from the source the
    /// same way the ratchet reads a permission guard.
    /// </summary>
    private static List<string> PortalProblems(IEnumerable<PortalWrite> writes)
    {
        List<string> problems = [];
        Regex portalGuard = new(@"PortalRoleGuard\s*\.\s*Refuses\s*\(\s*AccessRole\s*,\s*CustomerAccessRole\.(\w+)");

        foreach (IGrouping<string, PortalWrite> byFile in writes.GroupBy(w => w.File))
        {
            string source = WriteGuardSource.Read(byFile.Key);
            IReadOnlyList<WriteGuardSource.Method> methods = WriteGuardSource.Methods(source);
            IReadOnlySet<string> injected = WriteGuardSource.InjectedNames(source);
            IReadOnlySet<string> writing = WriteGuardSource.WritingMethods(source, new HashSet<string>());

            if (!Regex.IsMatch(source, @"\[Parameter\][^;{]*CustomerAccessRole\s+AccessRole\s*\{"))
            {
                problems.Add($"{byFile.Key}: takes no portal role ([Parameter] public CustomerAccessRole AccessRole)");
            }

            foreach (PortalWrite write in byFile)
            {
                List<WriteGuardSource.Method> named = [.. methods.Where(m => m.Name == write.Method)];

                if (named.Count == 0)
                {
                    problems.Add($"{write.File}: has no method {write.Method}");
                    continue;
                }

                foreach (WriteGuardSource.Method m in named)
                {
                    int firstWrite = FirstWrite(m, injected, writing);
                    List<string> asked = [.. portalGuard.Matches(m.Body).Where(g => g.Index < firstWrite).Select(g => g.Groups[1].Value)];

                    if (!asked.Contains(write.Role.ToString()))
                    {
                        string found = asked.Count == 0 ? "nothing" : string.Join(", ", asked);
                        problems.Add($"{write.File}: {write.Method} should ask the portal role {write.Role} before it writes; it asks {found}");
                    }
                }
            }
        }

        return problems;
    }

    // Where in a method its first write happens: a write call on an injected service, a save, or
    // a call to another method of the component that writes. The end of the body when none.
    private static int FirstWrite(WriteGuardSource.Method method, IReadOnlySet<string> injected, IReadOnlySet<string> writing)
    {
        int first = method.Body.Length;

        foreach (string write in WriteGuardSource.WritesIn(method.Body, injected))
        {
            string[] parts = write.Split('.');
            string pattern = parts.Length == 2
                ? $@"\b{Regex.Escape(parts[0])}\s*\??\.\s*{Regex.Escape(parts[1])}\s*[<(]"
                : $@"\.\s*{Regex.Escape(write)}\s*\(";
            Match match = Regex.Match(method.Body, pattern);

            if (match.Success)
            {
                first = Math.Min(first, match.Index);
            }
        }

        foreach (string other in writing.Where(w => w != method.Name))
        {
            Match call = Regex.Match(method.Body, $@"\b{Regex.Escape(other)}\b");

            if (call.Success)
            {
                first = Math.Min(first, call.Index);
            }
        }

        return first;
    }
}
