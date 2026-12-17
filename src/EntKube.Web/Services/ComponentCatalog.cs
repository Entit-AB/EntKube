namespace EntKube.Web.Services;

/// <summary>
/// A catalog entry describes a well-known component that EntKube can manage.
/// These are pre-configured with Helm chart details so operators only need
/// to choose which component to install and optionally tweak the values —
/// they never need to hunt for repo URLs, chart names, or recommended versions.
///
/// Think of this as a curated app store for Kubernetes infrastructure.
/// </summary>
public class CatalogEntry
{
    /// <summary>Unique key for this catalog entry (e.g. "kube-prometheus-stack").</summary>
    public required string Key { get; init; }

    /// <summary>Human-friendly display name (e.g. "Kube Prometheus Stack").</summary>
    public required string DisplayName { get; init; }

    /// <summary>Short description of what this component does.</summary>
    public required string Description { get; init; }

    /// <summary>Bootstrap icon class for the UI (e.g. "bi-graph-up").</summary>
    public required string Icon { get; init; }

    /// <summary>Category for grouping in the UI (e.g. "Monitoring", "Storage").</summary>
    public required string Category { get; init; }

    /// <summary>Component type to store on ClusterComponent.</summary>
    public string ComponentType { get; init; } = "HelmChart";

    /// <summary>
    /// A component that may no longer be installed, but whose entry has to stay resolvable.
    ///
    /// <para><see cref="ComponentCatalog.GetByCategory"/> leaves these out, so the Components tab
    /// does not offer them. Every other accessor keeps answering — <c>GetByKey</c>,
    /// <c>ResolveForComponent</c>, <c>FindByRelease</c> — because an operator with one already
    /// installed still needs its chart, its form fields and its release name to upgrade or
    /// uninstall it. Deleting the entry outright would strand exactly the installs that need to
    /// go away.</para>
    /// </summary>
    public bool Retired { get; init; }

    /// <summary>Helm repository URL where the chart lives.</summary>
    public required string HelmRepoUrl { get; init; }

    /// <summary>Chart name within the repo.</summary>
    public required string HelmChartName { get; init; }

    /// <summary>Recommended/tested version. Null means latest.</summary>
    public string? HelmChartVersion { get; init; }

    /// <summary>
    /// ManifestUrl only: corrections applied to objects of the release manifest on its way to the
    /// cluster. kubectl still fetches the URL; kustomize patches what it fetched, so the cluster never
    /// sees the uncorrected object. Each patch is written against the pinned URL and is reviewed with
    /// it when the URL is bumped.
    /// </summary>
    public IReadOnlyList<ManifestPatch> ManifestPatches { get; init; } = [];

    /// <summary>
    /// Overrides the Helm <c>--wait</c> timeout (Go duration, e.g. "30m0s"). Null uses the
    /// default 10m. Extend it for heavy charts or DaemonSets that roll out node-by-node and
    /// may take longer to become Ready on busy/constrained clusters.
    /// </summary>
    public string? InstallTimeout { get; init; }

    /// <summary>Default namespace where this should be deployed.</summary>
    public required string DefaultNamespace { get; init; }

    /// <summary>
    /// CRD names in "plural.group" form (e.g. "rabbitmqclusters.rabbitmq.com") whose
    /// presence on a cluster indicates this component is already installed. Used by the
    /// component scan to detect operators installed from raw manifests (ComponentType
    /// "ManifestUrl", e.g. via <c>kubectl apply</c> or Terraform) — these leave no
    /// "owner=helm" release secret, so the Helm scan can't see them. Detection succeeds
    /// if ANY listed CRD is present.
    /// </summary>
    public IReadOnlyList<string> DetectionCrds { get; init; } = [];

    /// <summary>
    /// A cluster-scoped custom resource whose live instances mark this manifest component
    /// as installed. Use this instead of <see cref="DetectionCrds"/> when CRD presence would
    /// false-positive because the CRD is owned by a dependency rather than this component.
    /// The Let's Encrypt ClusterIssuer is the motivating case: clusterissuers.cert-manager.io
    /// ships with cert-manager, so only the presence of an actual ClusterIssuer instance
    /// means this issuer was applied. See <see cref="DetectionResource"/>.
    /// </summary>
    public DetectionResource? DetectionResource { get; init; }
    /// <summary>
    /// The aggregated API (an APIService name, e.g. <c>v1beta1.metrics.k8s.io</c>) this component
    /// exists to serve, for components a cluster very often already has.
    ///
    /// <para>Managed Kubernetes ships some of these as add-ons: AKS, GKE, EKS, k3s, RKE2 and Gardener
    /// all run a metrics-server, in whichever namespace they chose, and usually not as a Helm release.
    /// Only one thing can serve an API, so installing the chart there fails on the existing APIService.
    /// The APIService is cluster-scoped and names the Service behind it, so it locates the existing
    /// server in any namespace. When it exists, an install tracks that server instead of installing
    /// a second one; see <see cref="ClusterProvidedComponents"/>.</para>
    /// </summary>
    public string? ProvidedByApiService { get; init; }

    /// <summary>
    /// Registry host serving this component's container image, when it is one EntKube publishes to a
    /// private registry (e.g. <c>entit.azurecr.io</c>). Set it and EntKube creates the image-pull Secret in
    /// the release namespace from its own configured credentials, so an operator never hand-builds one.
    ///
    /// Leave null for everything pulled from a public registry — which is every third-party component in
    /// this catalog, and why none of them has ever needed a pull secret.
    /// </summary>
    public string? ImageRegistryHost { get; init; }

    /// <summary>
    /// Manifest only: the manifest is EntKube's own, and every apply uses the catalog's current text
    /// rather than the copy stored when the component was registered.
    ///
    /// <para>A Manifest component normally keeps its own copy, because an operator may have edited it.
    /// For a workload EntKube itself publishes that is the wrong way round: the manifest carries the
    /// image version, so a stored copy pins the cluster to whatever was current on the day it was
    /// installed, and "apply" after an EntKube upgrade puts the old version back.</para>
    /// </summary>
    public bool ManifestFollowsCatalog { get; init; }

    /// <summary>
    /// The pod security level this component's namespace must enforce for its pods to be admitted:
    /// "privileged" for the few that work on the host itself. Null for everything else.
    ///
    /// <para>Talos, and any cluster hardened the same way, enforces "baseline" on every namespace
    /// but kube-system. A pod on the host network or with a host path is refused there, and the
    /// refusal is an event on a ReplicaSet, not a failed install. The namespace is labelled before
    /// the chart is installed; see <c>ComponentLifecycleService.NamespaceAdmitting</c>.</para>
    /// </summary>
    public string? PodSecurity { get; init; }

    /// <summary>Default release name for Helm.</summary>
    public string? DefaultReleaseName { get; init; }

    /// <summary>Default Helm values YAML that provides a sensible starting config.</summary>
    public string? DefaultValues { get; init; }

    /// <summary>
    /// Components that MUST be present on the cluster before this one can be installed.
    /// References other catalog entry keys. If any dependency is missing, the UI
    /// will warn the operator and block install until they're satisfied.
    /// </summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>
    /// Components that can satisfy a "group" dependency. For example, a component
    /// may depend on "ingress" which can be satisfied by either "traefik" or "istio".
    /// Keys here reference DependencyGroup names, not catalog entry keys.
    /// </summary>
    public IReadOnlyList<DependencyRequirement> RequiresOneOf { get; init; } = [];

    /// <summary>
    /// Dependencies that only apply when a form field has a particular value — e.g.
    /// OpenLDAP requires cert-manager only when TLS mode is "ClusterIssuer". These are
    /// evaluated against the operator's current form selections (falling back to the
    /// field's default) so the dependency appears exactly when it's actually needed.
    /// </summary>
    public IReadOnlyList<ConditionalDependency> ConditionalDependencies { get; init; } = [];

    /// <summary>
    /// The Services section this component is actually configured and applied from, when the
    /// Components tab is not where its configuration lives.
    ///
    /// <para>For a component like Stalwart the Components tab only starts the pod. Domains, the
    /// directory, the administrator and the listeners are authored in a Services tab and converged
    /// onto the running server by an explicit apply there — and a pod that has been installed but
    /// never applied is a running server with nothing configured. Without this pointer that fact
    /// is invisible: the install reports success, the pod is Ready, and nothing on the screen says
    /// there is a second step. (An operator spent a day inside that gap.)</para>
    /// </summary>
    public ServicesSection? ConfiguredIn { get; init; }

    /// <summary>
    /// Form fields that provide a user-friendly way to configure the most common
    /// Helm values. These render as simple form controls (text boxes, selects,
    /// toggles) so operators don't need to understand YAML for routine settings.
    /// An "Advanced" accordion always remains available for full YAML editing.
    /// </summary>
    public IReadOnlyList<ComponentFormField> FormFields { get; init; } = [];

    /// <summary>
    /// How one hostname is split across several of this chart's Services, for charts that expect a
    /// path-aware proxy in front of them. When set, an external route to this component renders one
    /// HTTPRoute rule per entry instead of sending the whole hostname to a single backend.
    ///
    /// <para>Harbor is the reason this exists. Its chart only omits the bundled nginx proxy when it is
    /// told something else is doing the path split — so EntKube has to do it, sending the registry and
    /// API paths to the core Service and everything else to the portal. Leaving it null keeps the
    /// single-backend behaviour every other component uses.</para>
    /// </summary>
    public IReadOnlyList<RouteBackend> RouteBackends { get; init; } = [];

    /// <summary>
    /// Why this component can only be added on the cluster page, or null when a caller who sends its
    /// Helm values has said everything the page's form would.
    ///
    /// <para>The cluster page's add form does more than fill in values for some components. After it
    /// registers one it writes its passwords into the vault, ties Keycloak or Harbor to a database,
    /// points Loki, Mimir, Tempo and Velero at a bucket, renders the mail stack's manifests and builds
    /// Let's Encrypt's solvers. Each of those keys on a kind of field — a vaulted secret, a password,
    /// a picker, or a pseudo-path such as <c>cnpg:</c> or <c>subchart:</c> that is not a place in the
    /// values at all. An entry whose fields are all plain values has none of that work to skip.</para>
    ///
    /// <para>⚠️ Read off the fields rather than a list of names, so a new entry with a vaulted
    /// password is refused the day it is added, without anybody having to remember to list it.</para>
    /// </summary>
    public string? WhyOnlyThePageCanAdd()
    {
        // A retired component is not offered anywhere: the entry stays only so installs that still
        // exist can be upgraded and removed.
        if (Retired)
        {
            return $"'{Key}' is retired from the catalog and is no longer installed anywhere.";
        }

        // Any field that is not a plain value means the page does setup of its own after
        // registering. The first one found is named, so the caller knows which part needs the form.
        ComponentFormField? setUpByThePage = FormFields.FirstOrDefault(field => !IsPlainValue(field));

        if (setUpByThePage is null)
        {
            return null;
        }

        return $"'{Key}' is set up by the cluster page's form after it is added (its '{setUpByThePage.Label}' "
            + "field is more than a Helm value), so add it on the cluster page. Once it is there, its values "
            + "can be changed and applied through the API.";
    }

    /// <summary>
    /// The Helm values a new install starts from: the catalog's YAML with every field's default
    /// merged in, which is what the page's add form holds before anybody touches it.
    ///
    /// <para>Not the bare <see cref="DefaultValues"/>: a field whose path the YAML leaves out — Traefik's
    /// Gateway API toggle, for one — would then be missing from an install made without the form.</para>
    /// </summary>
    public string StartingValues()
    {
        // Each field with a default contributes its value at its path. Fields the page keeps out of
        // the YAML (secrets, pseudo-paths, fields with no path) contribute nothing, as on the page.
        // Two fields may share a path (a choice and the field shown for one of its answers); the later
        // one wins, as it does in the page's merge.
        Dictionary<string, string> fieldDefaults = [];

        foreach (ComponentFormField field in FormFields)
        {
            if (!string.IsNullOrEmpty(field.DefaultValue)
                && !string.IsNullOrEmpty(field.YamlPath)
                && !field.StoreAsSecret
                && !field.IsPseudoPath)
            {
                fieldDefaults[field.YamlPath] = field.DefaultValue;
            }
        }

        string yaml = DefaultValues ?? "";

        // With nothing to merge the YAML is returned as written, comments and all — the same
        // short-cut the page's merge takes.
        return fieldDefaults.Count == 0 ? yaml : YamlFormMerger.MergeFormValues(yaml, fieldDefaults);
    }

    /// <summary>
    /// A field that only fills in a Helm value: typed text, a number, a toggle or a choice from a
    /// fixed list, kept in the values YAML at a real path.
    /// </summary>
    private static bool IsPlainValue(ComponentFormField field) =>
        !field.StoreAsSecret
        && !field.IsPseudoPath
        && !string.IsNullOrEmpty(field.YamlPath)
        && field.Type is FormFieldType.Text or FormFieldType.Number or FormFieldType.Toggle or FormFieldType.Select;
}

/// <summary>
/// One rule of a component's path split: the paths it claims, the Service they go to, and its port.
/// </summary>
/// <param name="PathPrefixes">
/// Path prefixes this backend serves. The catch-all entry is simply "/" — Gateway API matches the
/// longest prefix first, so the order rules appear in does not decide which one wins.
/// </param>
/// <param name="ServiceNameTemplate">
/// The Service name, with <c>{fullname}</c> standing in for the chart's own fullname (the release
/// name, or "{release}-{chart}" when the release name does not already contain the chart name).
/// Never a literal: a release named something other than the chart names every Service differently,
/// and a literal would route to a Service that does not exist on exactly those clusters.
/// </param>
/// <param name="Port">The Service port to send this traffic to.</param>
public sealed record RouteBackend(
    IReadOnlyList<string> PathPrefixes, string ServiceNameTemplate, int Port);

/// <summary>
/// A section of the tenant's Services tree, as the Components tab links to it.
/// </summary>
/// <param name="Key">The TenantExplorer section key (its <c>?section=</c> value), e.g. "mail".</param>
/// <param name="Label">What to call it in a sentence, e.g. "Services › Mail".</param>
/// <param name="RequiresApply">
/// True when the installed pod does nothing useful until configuration is applied from that section
/// (the mail server, the directory). False when the section is simply where the component is USED —
/// where Elasticsearch clusters or virtual machines are created — and the install is complete as it is.
/// The Components tab warns about the first and only points at the second.
/// </param>
public sealed record ServicesSection(string Key, string Label, bool RequiresApply = false);

/// <summary>
/// Identifies a cluster-scoped custom resource whose live instances signal that a
/// manifest-installed component is present. Detection lists the instances and, when
/// <see cref="Matches"/> is set, keeps only those whose serialized JSON contains that
/// substring — e.g. "letsencrypt.org" so a self-signed or CA ClusterIssuer doesn't
/// masquerade as the Let's Encrypt issuer.
/// </summary>
/// <param name="Group">API group, e.g. "cert-manager.io".</param>
/// <param name="Version">API version, e.g. "v1".</param>
/// <param name="Plural">Resource plural, e.g. "clusterissuers".</param>
/// <param name="Matches">Optional case-insensitive substring an instance's JSON must contain to count.</param>
public sealed record DetectionResource(string Group, string Version, string Plural, string? Matches = null)
{
    /// <summary>
    /// Whether one listed instance, as its JSON, counts as this component being installed. The
    /// resource need not be a custom one: built-in cluster-scoped kinds (an APIService, a CSIDriver)
    /// list the same way.
    /// </summary>
    public bool Accepts(string instanceJson) =>
        Matches is null || instanceJson.Contains(Matches, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A JSON Patch (RFC 6902) for one object of a ManifestUrl release manifest, applied by kustomize as
/// kubectl applies the URL. JSON Patch rather than a merge patch on purpose: its operations name exact
/// paths, so a release that moved or dropped the field fails the apply instead of silently not
/// patching it.
/// </summary>
/// <param name="Group">API group of the object, "" for the core group.</param>
/// <param name="Version">API version, e.g. "v1".</param>
/// <param name="Kind">Kind, e.g. "Deployment".</param>
/// <param name="Name">The object's name in the manifest.</param>
/// <param name="JsonPatch">The operations, as YAML or JSON.</param>
/// <param name="Reason">Why, in a phrase — shown in the acknowledgment next to the URL.</param>
public sealed record ManifestPatch(
    string Group, string Version, string Kind, string Name, string JsonPatch, string Reason);

/// <summary>
/// A dependency requirement where any one of several components can satisfy it.
/// For example, "ingress" can be satisfied by either Traefik or Istio.
/// </summary>
public class DependencyRequirement
{
    /// <summary>Human-readable name for this requirement (e.g. "Ingress Controller").</summary>
    public required string Label { get; init; }

    /// <summary>Catalog entry keys that can satisfy this requirement.</summary>
    public required IReadOnlyList<string> Options { get; init; }
}

/// <summary>
/// A dependency that only applies when a form field equals a specific value.
/// </summary>
/// <param name="DependencyKey">Catalog entry key that must be installed when the condition holds.</param>
/// <param name="WhenFieldKey">The <see cref="ComponentFormField.Key"/> whose value gates the dependency.</param>
/// <param name="EqualsValue">The value that activates the dependency (case-insensitive).</param>
public sealed record ConditionalDependency(string DependencyKey, string WhenFieldKey, string EqualsValue);

/// <summary>
/// The component catalog is a static, in-memory registry of all the infrastructure
/// components that EntKube knows how to manage out of the box. When an operator
/// wants to install something on a cluster, they pick from this catalog — the
/// Helm details are already filled in. They just configure the values if needed.
///
/// Components can declare dependencies on other components. The UI will show
/// which dependencies are satisfied and which are missing before allowing install.
/// Some dependencies are "one-of" — e.g. you need an ingress controller, but
/// it can be either Traefik or Istio.
///
/// Adding a new component to the platform is as simple as adding a new entry here.
/// </summary>
public static class ComponentCatalog
{
    /// <summary>
    /// All available catalog entries. Order here determines display order in the UI.
    /// </summary>
    public static IReadOnlyList<CatalogEntry> Entries { get; } =
    [
        // ── Ingress ──

        new CatalogEntry
        {
            Key = "gateway-api-crds",
            DisplayName = "Gateway API CRDs",
            Description = "Installs the Kubernetes Gateway API CRDs (experimental channel): HTTPRoute, TCPRoute, TLSRoute, UDPRoute, GRPCRoute, Gateway, GatewayClass. Required by Traefik and Istio Gateway API support. v1.5+ is required for inbound mTLS on customer routes — client-certificate validation (spec.tls.frontend) does not exist in the schema before it, and an older CRD prunes the field silently.",
            Icon = "bi-diagram-2",
            Category = "Ingress",
            ComponentType = "ManifestUrl",
            // Experimental channel, not standard: TCPRoute and UDPRoute (used by L4 routes) are
            // still experimental-only. v1.5 is the floor for client-certificate validation.
            HelmRepoUrl = "https://github.com/kubernetes-sigs/gateway-api/releases/download/v1.5.0/experimental-install.yaml",
            HelmChartName = "",
            DefaultNamespace = "gateway-system",
            DefaultReleaseName = "gateway-api-crds",
            // Applied from a raw manifest URL, so there's no owner=helm secret for the Helm
            // scan to find. Detect by the presence of the Gateway API CRDs themselves — they
            // ARE this component, so any one being present means it's installed.
            DetectionCrds =
            [
                "gateways.gateway.networking.k8s.io",
                "httproutes.gateway.networking.k8s.io",
                "gatewayclasses.gateway.networking.k8s.io"
            ],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "traefik",
            DisplayName = "Traefik (Gateway API)",
            Description = "Cloud-native ingress controller with Gateway API support. Handles TLS termination, routing, and load balancing using the standard Kubernetes Gateway API.",
            Icon = "bi-signpost-split",
            Category = "Ingress",
            HelmRepoUrl = "https://traefik.github.io/charts",
            HelmChartName = "traefik",
            DefaultNamespace = "traefik",
            DefaultReleaseName = "traefik",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "gateway-name", Label = "Gateway Name",
                    YamlPath = "gateway.name", Type = FormFieldType.Text,
                    DefaultValue = "traefik-gateway",
                    HelpText = "Name of the Gateway resource Traefik manages"
                },
                new ComponentFormField
                {
                    Key = "http-port", Label = "HTTP Port",
                    YamlPath = "ports.web.exposedPort", Type = FormFieldType.Number,
                    DefaultValue = "80"
                },
                new ComponentFormField
                {
                    Key = "https-port", Label = "HTTPS Port",
                    YamlPath = "ports.websecure.exposedPort", Type = FormFieldType.Number,
                    DefaultValue = "443"
                },
                new ComponentFormField
                {
                    Key = "gateway-api-provider", Label = "Enable Gateway API Provider",
                    YamlPath = "gatewayAPI.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Enable Traefik's Gateway API provider (requires gateway-api-crds installed)"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                }
            ],
            DefaultValues = """
                # Enable Gateway API provider (standard Kubernetes Gateway API)
                providers:
                  kubernetesGateway:
                    enabled: true
                
                # Gateway resource — Traefik will create and manage this
                gateway:
                  enabled: true
                  name: traefik-gateway
                  listeners:
                    - name: web
                      protocol: HTTP
                      port: 80
                    - name: websecure
                      protocol: HTTPS
                      port: 443
                      tls:
                        mode: Terminate
                        certificateRefs:
                          - name: wildcard-tls
                
                # Entrypoints
                ports:
                  web:
                    port: 8000
                    exposedPort: 80
                  websecure:
                    port: 8443
                    exposedPort: 443
                    tls:
                      enabled: true
                
                # Resource allocation
                resources:
                  requests:
                    memory: 128Mi
                    cpu: 100m
                
                gatewayAPI:
                  enabled: true
                """,
            Dependencies = ["gateway-api-crds"]
        },

        new CatalogEntry
        {
            Key = "istio",
            DisplayName = "Istio Gateway (External)",
            Description = "Internet-facing ingress gateway with Gateway API support. Provides a public LoadBalancer for external traffic entering the cluster.",
            Icon = "bi-diagram-3",
            Category = "Ingress",
            // Istio's own chart repository since 2026-12-16 — see IstioReleaseLocations.
            HelmRepoUrl = IstioReleaseLocations.ChartRepositoryUrl,
            HelmChartName = "gateway",
            DefaultNamespace = "istio-system",
            DefaultReleaseName = "istio-ingress-external",
            Dependencies = ["gateway-api-crds", "istio-base"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "service-type", Label = "Service Type",
                    YamlPath = "service.type", Type = FormFieldType.Select,
                    DefaultValue = "LoadBalancer",
                    Options = ["LoadBalancer", "NodePort", "ClusterIP"],
                    HelpText = "How the external gateway is exposed"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                }
            ],
            DefaultValues = """
                # Istio External Gateway — internet-facing LoadBalancer
                # Requires istio-base (istiod) to be installed first

                service:
                  type: LoadBalancer
                  # Repeats the chart's own defaults because setting `ports` replaces the whole
                  # list — dropping status-port, 80 or 443 here would take the gateway offline.
                  ports:
                    - name: status-port
                      port: 15021
                      protocol: TCP
                      targetPort: 15021
                    - name: http2
                      port: 80
                      protocol: TCP
                      targetPort: 80
                    - name: https
                      port: 443
                      protocol: TCP
                      targetPort: 443
                    # Mutual TLS for customer apps. Client-certificate validation is a per-port
                    # property of the Gateway, so routes requiring a client certificate are served
                    # here instead of on 443 — where a CA would demand a certificate from every
                    # co-hosted hostname. Costs no extra LoadBalancer: same Service, same IP.
                    - name: https-mtls
                      port: 8443
                      protocol: TCP
                      targetPort: 8443

                # High availability. Every hostname on the cluster enters through this one
                # Deployment, so a single replica makes an ordinary node drain a full external
                # outage. The chart refuses to render the PodDisruptionBudget unless minReplicas
                # is above 1, which is why the two settings arrive together.
                autoscaling:
                  minReplicas: 2
                podDisruptionBudget:
                  minAvailable: 1

                # Resource allocation
                resources:
                  requests:
                    memory: 128Mi
                    cpu: 100m
                """
        },

        new CatalogEntry
        {
            Key = "istio-internal",
            DisplayName = "Istio Gateway (Internal)",
            Description = "Internal ingress gateway for private/mesh-internal traffic. Provides a private LoadBalancer only reachable from within the network (VPC/VNET).",
            Icon = "bi-diagram-3",
            Category = "Ingress",
            // Istio's own chart repository since 2026-12-16 — see IstioReleaseLocations.
            HelmRepoUrl = IstioReleaseLocations.ChartRepositoryUrl,
            HelmChartName = "gateway",
            DefaultNamespace = "istio-system",
            DefaultReleaseName = "istio-ingress-internal",
            Dependencies = ["gateway-api-crds", "istio-base"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "service-type", Label = "Service Type",
                    YamlPath = "service.type", Type = FormFieldType.Select,
                    DefaultValue = "LoadBalancer",
                    Options = ["LoadBalancer", "NodePort", "ClusterIP"],
                    HelpText = "How the internal gateway is exposed"
                },
                new ComponentFormField
                {
                    Key = "internal-annotation", Label = "Internal LB Annotation",
                    YamlPath = "service.annotations.networking\\.istio\\.io/internal", Type = FormFieldType.Text,
                    DefaultValue = "true",
                    HelpText = "Cloud provider annotation to make the LB internal (override per provider)"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                }
            ],
            DefaultValues = """
                # Istio Internal Gateway — private LoadBalancer (not internet-facing)
                # Requires istio-base (istiod) to be installed first
                
                service:
                  type: LoadBalancer
                  annotations:
                    # Generic internal annotation — override with your cloud provider's annotation:
                    # Azure: service.beta.kubernetes.io/azure-load-balancer-internal: "true"
                    # GCP: cloud.google.com/load-balancer-type: "Internal"
                    # AWS: service.beta.kubernetes.io/aws-load-balancer-scheme: "internal"
                    networking.istio.io/internal: "true"

                # High availability — same reasoning as the external gateway, applied to the
                # mesh-internal path.
                autoscaling:
                  minReplicas: 2
                podDisruptionBudget:
                  minAvailable: 1

                # Resource allocation
                resources:
                  requests:
                    memory: 128Mi
                    cpu: 100m
                """
        },

        new CatalogEntry
        {
            Key = "istio-base",
            DisplayName = "Istio Control Plane",
            Description = "Installs Istio CRDs (base) and the istiod control plane in one step. Required foundation for Istio service mesh — manages proxies, certificates, and Gateway API routing.",
            Icon = "bi-diagram-3",
            Category = "Ingress",
            // Istio's own chart repository since 2026-12-16 — see IstioReleaseLocations.
            HelmRepoUrl = IstioReleaseLocations.ChartRepositoryUrl,
            HelmChartName = "base",
            DefaultNamespace = "istio-system",
            DefaultReleaseName = "istio-base",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-istiod", Label = "Install istiod control plane",
                    YamlPath = "subchart:istiod", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Install the Istio control plane (istiod) alongside the base CRDs",
                    SubchartDefaultValues = """
                        # Where every Istio image comes from: istiod's own, and — through injection —
                        # the proxy of every gateway and sidecar on the cluster (the gateways say
                        # `image: auto`, so this one line decides them too).
                        #
                        # Written down because the chart's own default stopped working. Istio shut
                        # its Google-hosted registries for good on 2026-12-16 at 15:00 UTC (they are
                        # named in IstioReleaseLocations), and publishes images on Docker Hub only.
                        # With no hub set, istiod fell back to the retired registry, and the next time
                        # production's pods moved to fresh nodes istiod and both ingress gateways sat in
                        # ImagePullBackOff for nine hours.
                        global:
                          hub: docker.io/istio

                        # Enable Gateway API support in istiod
                        pilot:
                          env:
                            PILOT_ENABLE_GATEWAY_API: "true"
                            PILOT_ENABLE_GATEWAY_API_STATUS: "true"
                            PILOT_ENABLE_GATEWAY_API_DEPLOYMENT_CONTROLLER: "true"
                            # TCPRoute and UDPRoute are alpha in Gateway API, and istiod ignores
                            # them unless this is set — it accepts the Gateway, programs the
                            # LoadBalancer, then attaches no listener and reports
                            # "protocol TCP is supported, but only when
                            # PILOT_ENABLE_ALPHA_GATEWAY_API=true is configured" on the listener.
                            # EntKube emits both kinds (see ExternalRouteService's L4 gateway and
                            # the wg-easy component), so leaving this off ships L4 gateways that
                            # cost a public IP and route nothing.
                            PILOT_ENABLE_ALPHA_GATEWAY_API: "true"

                          # Two replicas so a node drain or an upgrade cannot take the whole
                          # control plane with it. Config pushes stop when istiod does: existing
                          # proxies keep their last-known config, but no route, listener or
                          # certificate change reaches the data plane until it comes back.
                          autoscaleMin: 2

                        # Resource allocation
                        resources:
                          requests:
                            memory: 256Mi
                            cpu: 100m
                        """
                },
                // Which registry Istio's images come from, chosen per cluster. A value in istiod's
                // values (the "subchart:istiod:" prefix), not the base chart's: the base chart pulls no
                // image. Stored with the component beside the istiod marker, and laid over the values
                // above on every install, upgrade and re-apply — so a mirror chosen for a cluster is not
                // put back to Docker Hub by the next apply. Empty means the default.
                new ComponentFormField
                {
                    Key = "istio-image-registry", Label = "Istio image registry",
                    YamlPath = "subchart:istiod:global:hub", Type = FormFieldType.Text,
                    DefaultValue = IstioReleaseLocations.ImageHub,
                    Placeholder = "e.g. docker.io/istio, myregistry.example.com/istio",
                    HelpText = "Where istiod and every gateway pull Istio's images from — Docker Hub by default; "
                        + "a mirror of your own keeps the cluster up when a public registry changes its rules."
                }
            ],
            Dependencies = ["gateway-api-crds"]
        },

        // ── Certificate Management ──

        new CatalogEntry
        {
            Key = "cert-manager",
            DisplayName = "cert-manager",
            Description = "Automatic TLS certificate management for Kubernetes. Issues and renews certificates from Let's Encrypt and other CAs. Required for HTTPS on exposed services.",
            Icon = "bi-file-earmark-lock",
            Category = "Certificate Management",
            HelmRepoUrl = "https://charts.jetstack.io",
            HelmChartName = "cert-manager",
            DefaultNamespace = "cert-manager",
            DefaultReleaseName = "cert-manager",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-crds", Label = "Install CRDs",
                    YamlPath = "crds.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Install cert-manager Custom Resource Definitions"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "50m", Placeholder = "e.g. 50m, 100m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                }
            ],
            DefaultValues = """
                # Install CRDs with the chart
                crds:
                  enabled: true

                # Resource allocation
                resources:
                  requests:
                    memory: 128Mi
                    cpu: 50m
                """
        },

        new CatalogEntry
        {
            Key = "letsencrypt-issuer",
            DisplayName = "Let's Encrypt ClusterIssuer",
            Description = "Configures a ClusterIssuer that uses Let's Encrypt to automatically issue and renew TLS certificates. Supports HTTP-01 (Gateway API) and DNS-01 challenge solvers — both can be active simultaneously — with DNS-01 across Azure DNS, Cloudflare, AWS Route53, or Google Cloud DNS.",
            Icon = "bi-lock",
            Category = "Certificate Management",
            HelmRepoUrl = "https://charts.jetstack.io",
            HelmChartName = "letsencrypt-issuer",
            DefaultNamespace = "cert-manager",
            DefaultReleaseName = "letsencrypt-issuer",
            Dependencies = ["cert-manager"],
            ComponentType = "Manifest",
            // The clusterissuers CRD ships with cert-manager, so CRD presence can't tell us
            // whether a Let's Encrypt issuer was actually applied. Detect the live instance
            // instead, keeping only ACME issuers pointed at Let's Encrypt.
            DetectionResource = new DetectionResource(
                "cert-manager.io", "v1", "clusterissuers", Matches: "letsencrypt.org"),
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "acme-email", Label = "ACME Email",
                    YamlPath = "spec.acme.email", Type = FormFieldType.Text,
                    DefaultValue = "ops@example.com",
                    Placeholder = "ops@yourdomain.com",
                    HelpText = "Contact email for Let's Encrypt notifications"
                },
                new ComponentFormField
                {
                    Key = "acme-server", Label = "ACME Server",
                    YamlPath = "spec.acme.server", Type = FormFieldType.Select,
                    DefaultValue = "https://acme-v02.api.letsencrypt.org/directory",
                    Options = ["https://acme-v02.api.letsencrypt.org/directory", "https://acme-staging-v02.api.letsencrypt.org/directory"],
                    HelpText = "Use staging for testing, production for real certificates"
                },
                // ── Challenge solver selection ──
                // These carry an empty YamlPath: they are read by LetsEncryptSolverBuilder,
                // which constructs the spec.acme.solvers list, rather than being merged directly.
                new ComponentFormField
                {
                    Key = "enable-http01", Label = "HTTP-01 solver (Gateway API)",
                    YamlPath = "", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Solve challenges over HTTP via the cluster's ingress Gateway. Good default for standard certificates."
                },
                new ComponentFormField
                {
                    Key = "enable-dns01", Label = "DNS-01 solver",
                    YamlPath = "", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Solve challenges via DNS. Required for wildcard (*.example.com) certificates."
                },
                new ComponentFormField
                {
                    Key = "dns-provider", Label = "DNS-01 Provider",
                    YamlPath = "", Type = FormFieldType.Select,
                    Options = ["azure", "cloudflare", "route53", "google"],
                    Placeholder = "— select DNS provider —",
                    DependsOnKey = "enable-dns01", DependsOnValue = "true",
                    HelpText = "Which DNS provider hosts your zone."
                },

                // Azure DNS
                new ComponentFormField
                {
                    Key = "dns-zone", Label = "Azure — Hosted Zone",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "example.com",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Azure DNS zone name (e.g. example.com)"
                },
                new ComponentFormField
                {
                    Key = "dns-resource-group", Label = "Azure — Resource Group",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "my-dns-rg",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Azure resource group containing the DNS zone"
                },
                new ComponentFormField
                {
                    Key = "dns-subscription-id", Label = "Azure — Subscription ID",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "00000000-0000-0000-0000-000000000000",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Azure subscription ID containing the DNS zone"
                },
                new ComponentFormField
                {
                    Key = "dns-tenant-id", Label = "Azure — Tenant ID",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "00000000-0000-0000-0000-000000000000",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Azure AD tenant ID for the service principal"
                },
                new ComponentFormField
                {
                    Key = "dns-client-id", Label = "Azure — Client ID",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "00000000-0000-0000-0000-000000000000",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Service principal (app registration) client ID"
                },
                new ComponentFormField
                {
                    Key = "dns-client-secret", Label = "Azure — Client Secret",
                    YamlPath = "", Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    SecretName = "azuredns-client-secret",
                    KubernetesSecretName = "azuredns-config",
                    KubernetesSecretNamespace = "cert-manager",
                    DependsOnKey = "dns-provider", DependsOnValue = "azure",
                    HelpText = "Service principal client secret — stored in vault and synced to K8s Secret 'azuredns-config'"
                },

                // Cloudflare
                new ComponentFormField
                {
                    Key = "cloudflare-api-token", Label = "Cloudflare — API Token",
                    YamlPath = "", Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    SecretName = "cloudflare-api-token",
                    KubernetesSecretName = "cloudflare-api-token-secret",
                    KubernetesSecretNamespace = "cert-manager",
                    DependsOnKey = "dns-provider", DependsOnValue = "cloudflare",
                    HelpText = "Scoped API token with Zone.DNS edit rights — stored in vault, synced to K8s Secret 'cloudflare-api-token-secret'"
                },

                // AWS Route53
                new ComponentFormField
                {
                    Key = "route53-region", Label = "Route53 — Region",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "eu-west-1",
                    DependsOnKey = "dns-provider", DependsOnValue = "route53",
                    HelpText = "AWS region for the Route53 API"
                },
                new ComponentFormField
                {
                    Key = "route53-hosted-zone-id", Label = "Route53 — Hosted Zone ID (optional)",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "Z0123456789ABC",
                    DependsOnKey = "dns-provider", DependsOnValue = "route53",
                    HelpText = "Restrict the issuer to a specific hosted zone (optional)"
                },
                new ComponentFormField
                {
                    Key = "route53-access-key-id", Label = "Route53 — Access Key ID",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "AKIA...",
                    DependsOnKey = "dns-provider", DependsOnValue = "route53",
                    HelpText = "IAM access key ID with Route53 change permissions"
                },
                new ComponentFormField
                {
                    Key = "route53-secret-access-key", Label = "Route53 — Secret Access Key",
                    YamlPath = "", Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    SecretName = "route53-secret-access-key",
                    KubernetesSecretName = "route53-credentials",
                    KubernetesSecretNamespace = "cert-manager",
                    DependsOnKey = "dns-provider", DependsOnValue = "route53",
                    HelpText = "IAM secret access key — stored in vault, synced to K8s Secret 'route53-credentials'"
                },

                // Google Cloud DNS
                new ComponentFormField
                {
                    Key = "clouddns-project", Label = "Google — Project ID",
                    YamlPath = "", Type = FormFieldType.Text, Placeholder = "my-gcp-project",
                    DependsOnKey = "dns-provider", DependsOnValue = "google",
                    HelpText = "GCP project ID hosting the Cloud DNS zone"
                },
                new ComponentFormField
                {
                    Key = "clouddns-service-account", Label = "Google — Service Account JSON",
                    YamlPath = "", Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    SecretName = "clouddns-service-account",
                    KubernetesSecretName = "clouddns-sa",
                    KubernetesSecretNamespace = "cert-manager",
                    DependsOnKey = "dns-provider", DependsOnValue = "google",
                    HelpText = "Service account key JSON with dns.admin — stored in vault, synced to K8s Secret 'clouddns-sa'"
                }
            ],
            // No solvers here — LetsEncryptSolverBuilder appends HTTP-01 and/or DNS-01
            // solvers based on the form selections above.
            DefaultValues = """
                apiVersion: cert-manager.io/v1
                kind: ClusterIssuer
                metadata:
                  name: letsencrypt-prod
                spec:
                  acme:
                    server: https://acme-v02.api.letsencrypt.org/directory
                    email: ops@example.com
                    privateKeySecretRef:
                      name: letsencrypt-prod-key
                """
        },

        new CatalogEntry
        {
            Key = "trust-manager",
            DisplayName = "trust-manager",
            Description = "Distributes CA trust bundles across the cluster. Syncs a set of trusted CA certificates into a ConfigMap (or Secret) in every selected namespace so workloads can mount a common trust store. Companion to cert-manager; drives the CA & Trust management UI.",
            Icon = "bi-patch-check",
            Category = "Certificate Management",
            HelmRepoUrl = "https://charts.jetstack.io",
            HelmChartName = "trust-manager",
            HelmChartVersion = "v0.24.0",
            DefaultNamespace = "cert-manager",
            DefaultReleaseName = "trust-manager",
            Dependencies = ["cert-manager"],
            // trust-manager ships the Bundle CRD; detect it directly so an out-of-band
            // install (kubectl/Terraform) is still recognised by the component scan.
            DetectionCrds = ["bundles.trust.cert-manager.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "trust-namespace", Label = "Trust namespace",
                    YamlPath = "app.trust.namespace", Type = FormFieldType.Text,
                    DefaultValue = "cert-manager",
                    HelpText = "Namespace trust-manager watches for source ConfigMaps/Secrets referenced by Bundles."
                },
                new ComponentFormField
                {
                    Key = "enable-secret-targets", Label = "Allow Secret targets",
                    YamlPath = "secretTargets.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Permit Bundles to write their trust store to a Secret (not just a ConfigMap). Required if you distribute a bundle as a Secret. Note this grants trust-manager read access to every Secret in the cluster — Kubernetes RBAC cannot scope list/watch to named Secrets."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "50m", Placeholder = "e.g. 50m, 100m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "80Mi", Placeholder = "e.g. 80Mi, 128Mi"
                }
            ],
            DefaultValues = """
                # Namespace trust-manager watches for Bundle source material.
                app:
                  trust:
                    namespace: cert-manager

                # Only enable if you distribute trust bundles as Secrets rather than ConfigMaps.
                # authorizedSecretsAll MUST accompany enabled:true — the chart gates the
                # cluster-scoped Secret RBAC on it, while `enabled` alone still passes
                # --secret-targets-enabled to the binary. Without it trust-manager starts a
                # cluster-wide Secret informer it has no permission to list, the bundles cache
                # never syncs, and the pod crash-loops. It is inert while enabled is false.
                secretTargets:
                  enabled: false
                  authorizedSecretsAll: true

                resources:
                  requests:
                    memory: 80Mi
                    cpu: 50m
                """
        },

        // ── Monitoring ──

        new CatalogEntry
        {
            Key = "kube-prometheus-stack",
            DisplayName = "Kube Prometheus Stack",
            Description = "Full monitoring stack with Prometheus, Grafana, and Alertmanager. Provides metrics collection, dashboards, and alerting for your cluster. Can be exposed externally via Gateway API.",
            Icon = "bi-graph-up",
            Category = "Monitoring",
            HelmRepoUrl = "https://prometheus-community.github.io/helm-charts",
            HelmChartName = "kube-prometheus-stack",
            // Pinned: unpinned, every install got whatever chart was newest that day, so what
            // kube-state-metrics exports, how the kubelet is scraped and which values keys exist all
            // varied by cluster. 93.9.0 is the version the scrape defaults below were verified with.
            HelmChartVersion = "93.9.0",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "kube-prometheus-stack",
            // Heavy: Prometheus + Grafana + Alertmanager + a node-exporter DaemonSet + CRDs.
            InstallTimeout = "30m0s",
            RequiresOneOf =
            [
                new DependencyRequirement
                {
                    Label = "Ingress Controller",
                    Options = ["traefik", "istio"]
                }
            ],
            Dependencies = ["cert-manager", "letsencrypt-issuer"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "grafana-password", Label = "Grafana Admin Password",
                    YamlPath = "grafana.adminPassword", Type = FormFieldType.Password,
                    DefaultValue = "admin",
                    HelpText = "Password for the Grafana 'admin' user — stored encrypted in the vault",
                    StoreAsSecret = true,
                    SecretName = "GRAFANA_ADMIN_PASSWORD"
                },
                new ComponentFormField
                {
                    Key = "grafana-enabled", Label = "Enable Grafana",
                    YamlPath = "grafana.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true"
                },
                new ComponentFormField
                {
                    Key = "grafana-version", Label = "Grafana Version",
                    YamlPath = "grafana.image.tag", Type = FormFieldType.Text,
                    DefaultValue = "13.1.0", Placeholder = "e.g. 13.1.0",
                    HelpText = "Grafana application image tag to run. Pinned by default; change to upgrade/downgrade."
                },
                new ComponentFormField
                {
                    Key = "alertmanager-enabled", Label = "Enable Alertmanager",
                    YamlPath = "alertmanager.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true"
                },
                new ComponentFormField
                {
                    Key = "retention", Label = "Prometheus Retention",
                    YamlPath = "prometheus.prometheusSpec.retention", Type = FormFieldType.Text,
                    DefaultValue = "15d", Placeholder = "e.g. 15d, 30d, 90d",
                    HelpText = "How long to keep metrics data"
                },
                new ComponentFormField
                {
                    Key = "prom-storage-size", Label = "Prometheus Storage Size",
                    YamlPath = "prometheus.prometheusSpec.storageSpec.volumeClaimTemplate.spec.resources.requests.storage",
                    Type = FormFieldType.Text,
                    DefaultValue = "20Gi", Placeholder = "e.g. 20Gi, 50Gi",
                    HelpText = "Disk for the metrics history. Without it Prometheus keeps its history in the pod and loses it on every restart, whatever the retention says. On an install that has no disk yet, saving this restarts Prometheus onto the new volume and the history kept in the pod so far is not carried over. Size it to retention × ingest; it can be raised later on a storage class that allows expansion."
                },
                new ComponentFormField
                {
                    Key = "prom-cpu-request", Label = "Prometheus CPU Request",
                    YamlPath = "prometheus.prometheusSpec.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "250m", Placeholder = "e.g. 250m, 500m"
                },
                new ComponentFormField
                {
                    Key = "prom-memory-request", Label = "Prometheus Memory Request",
                    YamlPath = "prometheus.prometheusSpec.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi"
                }
            ],
            DefaultValues = """
                # Grafana configuration
                grafana:
                  enabled: true
                  adminPassword: admin
                  image:
                    tag: "13.1.0"
                
                # Alertmanager configuration
                alertmanager:
                  enabled: true
                
                # Prometheus configuration
                prometheus:
                  prometheusSpec:
                    retention: 15d
                    resources:
                      requests:
                        memory: 512Mi
                        cpu: 250m
                    # Scrape the PodMonitors/ServiceMonitors that other operators create —
                    # CNPG databases, Strimzi, RabbitMQ and friends. At the chart default
                    # (true) Prometheus selects only monitors labelled with its own Helm
                    # release, so those operator-created ones are silently never scraped.
                    podMonitorSelectorNilUsesHelmValues: false
                    serviceMonitorSelectorNilUsesHelmValues: false
                    probeSelectorNilUsesHelmValues: false
                    scrapeConfigSelectorNilUsesHelmValues: false
                    ruleSelectorNilUsesHelmValues: false
                    # The metrics history on a volume. Without a storageSpec the chart keeps the
                    # TSDB on an emptyDir, so every restart or reschedule starts from nothing.
                    storageSpec:
                      volumeClaimTemplate:
                        spec:
                          accessModes: ["ReadWriteOnce"]
                          resources:
                            requests:
                              storage: 20Gi
                    # Pods that ask to be scraped with the usual annotations: prometheus.io/scrape,
                    # /port, /path and /scheme. Only annotated pods: an app opts in, nothing is
                    # scraped that nobody asked for.
                    #
                    # A pod is discovered once per container (init containers included), and the
                    # port annotation rewrites all of those to one address. They collapse into ONE
                    # target only if nothing tells them apart, so no label may come from the
                    # container: with a `container` label a pod with a sidecar was scraped twice and
                    # every sum over it doubled. A container without a port is dropped unless the
                    # pod names one, because its only address is the pod on port 80.
                    additionalScrapeConfigs:
                      - job_name: kubernetes-pods-annotated
                        kubernetes_sd_configs:
                          - role: pod
                        relabel_configs:
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_scrape]
                            action: keep
                            regex: "true"
                          - source_labels: [__meta_kubernetes_pod_phase]
                            action: drop
                            regex: Pending|Succeeded|Failed|Unknown
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_port, __meta_kubernetes_pod_container_port_number]
                            action: drop
                            regex: ;
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_scheme]
                            action: replace
                            regex: (https?)
                            target_label: __scheme__
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_path]
                            action: replace
                            regex: (.+)
                            target_label: __metrics_path__
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_port, __meta_kubernetes_pod_ip]
                            action: replace
                            regex: (\d+);(([A-Fa-f0-9]{1,4}::?){1,7}[A-Fa-f0-9]{1,4})
                            replacement: "[$2]:$1"
                            target_label: __address__
                          - source_labels: [__meta_kubernetes_pod_annotation_prometheus_io_port, __meta_kubernetes_pod_ip]
                            action: replace
                            regex: (\d+);((([0-9]+?)(\.|$)){4})
                            replacement: "$2:$1"
                            target_label: __address__
                          - source_labels: [__meta_kubernetes_namespace]
                            target_label: namespace
                          - source_labels: [__meta_kubernetes_pod_name]
                            target_label: pod
                          - action: labelmap
                            regex: __meta_kubernetes_pod_label_(app_kubernetes_io_name|app_kubernetes_io_instance)

                # ── External access via Gateway API HTTPRoutes ──
                # Uncomment and adjust the hostnames to expose services externally.
                # Requires an ingress controller (Traefik or Istio) and cert-manager.
                
                # grafana:
                #   ingress:
                #     enabled: false  # We use HTTPRoute instead
                # ---
                # To expose Grafana, apply an HTTPRoute like:
                # apiVersion: gateway.networking.k8s.io/v1
                # kind: HTTPRoute
                # metadata:
                #   name: grafana
                #   namespace: monitoring
                #   annotations:
                #     cert-manager.io/cluster-issuer: letsencrypt-prod
                # spec:
                #   parentRefs:
                #     - name: traefik-gateway
                #       namespace: traefik
                #   hostnames:
                #     - grafana.example.com
                #   rules:
                #     - backendRefs:
                #         - name: kube-prometheus-stack-grafana
                #           port: 80
                """
                // EntKube's own alert rules. Kept in their own file so the rules and the reason
                // for each can be read in one place.
                + PlatformAlertRules.HelmValues
        },

        new CatalogEntry
        {
            Key = "loki",
            DisplayName = "Grafana Loki",
            Description = "Log aggregation system. Collects, indexes, and queries logs from all pods on the cluster. Integrates with Grafana for log browsing and with the EntKube log viewer.",
            Icon = "bi-journal-text",
            Category = "Monitoring",
            HelmRepoUrl = "https://grafana.github.io/helm-charts",
            HelmChartName = "loki",
            HelmChartVersion = "6.30.0",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "loki",
            // Stateful (persistence + optional S3) — can be slow to become Ready.
            InstallTimeout = "20m0s",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "loki-version", Label = "Loki Version",
                    YamlPath = "loki.image.tag", Type = FormFieldType.Text,
                    DefaultValue = "3.7.0", Placeholder = "e.g. 3.7.0",
                    HelpText = "Loki application image tag to run. Pinned by default; change to upgrade/downgrade."
                },
                new ComponentFormField
                {
                    Key = "deployment-mode", Label = "Deployment Mode",
                    YamlPath = "deploymentMode", Type = FormFieldType.Select,
                    DefaultValue = "SingleBinary",
                    Options = ["SingleBinary", "SimpleScalable"],
                    HelpText = "SingleBinary runs all Loki components in one pod — suitable for most clusters. SimpleScalable splits read/write/backend for higher throughput."
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "S3 Chunk Storage",
                    YamlPath = "loki:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for log chunk storage. Leave empty to use local filesystem (not recommended for production)."
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "singleBinary.persistence.storageClass", Type = FormFieldType.Text,
                    Placeholder = "e.g. local-path, longhorn, standard",
                    HelpText = "StorageClass for the data volume. Run 'kubectl get storageclass' to find the name. Use '-' to disable dynamic provisioning."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "singleBinary.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "singleBinary.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                },
                new ComponentFormField
                {
                    Key = "cpu-limit", Label = "CPU Limit",
                    YamlPath = "singleBinary.resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "1000m", Placeholder = "e.g. 500m, 1000m",
                    HelpText = "Required on clusters that enforce a LimitRange — pods without limits are rejected."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "singleBinary.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "1Gi", Placeholder = "e.g. 1Gi, 2Gi",
                    HelpText = "Hard memory cap. Loki's startup (TSDB index + WAL replay) is the memory peak — set this well above the request, or the pod gets OOMKilled mid-replay and crashloops."
                },
                // Hidden secret fields — written by LokiService.WriteStorageHelmValuesAsync,
                // injected at install time via InjectSecretsIntoValuesAsync.
                new ComponentFormField
                {
                    Key = "loki-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "loki.storage.s3.accessKeyId", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "loki-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "loki-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "loki.storage.s3.secretAccessKey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "loki-s3-secret-key", Hidden = true
                }
            ],
            DefaultValues = """
                deploymentMode: SingleBinary

                loki:
                  image:
                    tag: "3.7.0"
                  auth_enabled: false
                  commonConfig:
                    replication_factor: 1
                    # Working dir / data root — the singleBinary PVC is mounted here, so all
                    # write paths below must live under it (the rootfs is read-only).
                    path_prefix: /var/loki
                  storage:
                    type: filesystem
                    # Pin the filesystem object store to the mounted volume. Without explicit
                    # directories the store path resolves to an empty/relative path, so chunk
                    # writes and loki_cluster_seed.json land on the read-only root FS and the
                    # ingester fails every flush ("store put chunk: mkdir fake: read-only
                    # file system"), which stalls the rollout until the helm --wait deadline.
                    filesystem:
                      chunks_directory: /var/loki/chunks
                      rules_directory: /var/loki/rules
                  # Explicit schema instead of useTestSchema (which is documented for quick
                  # testing only and does not wire up persistent filesystem paths). Mirrors the
                  # chart's test schema exactly so any already-written chunks stay queryable.
                  schemaConfig:
                    configs:
                      - from: "2024-04-01"
                        store: tsdb
                        object_store: filesystem
                        schema: v13
                        index:
                          prefix: index_
                          period: 24h
                  # The chart hardens Loki (non-root 10001, drop ALL); only seccompProfile
                  # is missing — add it without disturbing the chart's fsGroup/uid defaults
                  # (deep-merged).
                  podSecurityContext:
                    seccompProfile:
                      type: RuntimeDefault
                  # Loki's filesystem object store and assorted /tmp scratch writes need a
                  # writable rootfs, so the chart's default readOnlyRootFilesystem: true breaks
                  # startup ("read-only file system" on chunk flush / temp writes). Disable it
                  # for the Loki container only; the rest of the chart's hardening (drop ALL,
                  # no-privesc, non-root) is left intact. Mirrors the MinIO entry, which also
                  # writes to local paths.
                  containerSecurityContext:
                    readOnlyRootFilesystem: false
                  # Promote the OTLP resource attributes the EntKube Telemetry Collector
                  # (otel-collector) sets — namespace/pod/container/app/node — to stream
                  # labels under their SHORT names, so logs ingested via Loki's OTLP
                  # endpoint carry the exact labels the EntKube log viewer's LogQL filters
                  # on (BuildLogQL). Without this, Loki's OTLP path would emit sanitized
                  # names (k8s_namespace_name, …) and the namespace/pod dropdowns would be
                  # empty. Harmless for logs pushed the classic way (Alloy → /loki push),
                  # which already carry these labels directly.
                  limits_config:
                    otlp_config:
                      resource_attributes:
                        attributes_config:
                          - action: index_label
                            attributes: [namespace, pod, container, app, node]

                # Same seccomp gap on the gateway (nginx) pod.
                gateway:
                  podSecurityContext:
                    seccompProfile:
                      type: RuntimeDefault

                singleBinary:
                  replicas: 1
                  persistence:
                    enabled: true
                    size: 10Gi
                  resources:
                    requests:
                      cpu: 100m
                      memory: 256Mi
                    # Startup (TSDB index + WAL replay) is the memory peak, not steady state.
                    # Keep the limit well above the request, or the pod is OOMKilled mid-replay
                    # and crashloops (the loki-canary then replays its spot-checks each restart).
                    limits:
                      cpu: 1000m
                      memory: 1Gi

                # Disable distributed components for SingleBinary mode
                read:
                  replicas: 0
                write:
                  replicas: 0
                backend:
                  replicas: 0

                # The chart enables Memcached caches by default with 8 GiB requests each,
                # which is excessive for most clusters. Disable them for SingleBinary.
                chunksCache:
                  enabled: false
                resultsCache:
                  enabled: false
                """
        },

        new CatalogEntry
        {
            Key = "mimir",
            DisplayName = "Grafana Mimir",
            Description = "Horizontally scalable, long-term storage for Prometheus metrics. Runs the ingest-storage architecture (writes buffer through Kafka before reaching ingesters), so it requires the Apache Kafka Cluster component. Prometheus-compatible query API — the remote-write target for kube-prometheus-stack or Grafana Alloy.",
            Icon = "bi-graph-up",
            Category = "Monitoring",
            HelmRepoUrl = "https://grafana.github.io/helm-charts",
            HelmChartName = "mimir-distributed",
            HelmChartVersion = "6.1.0",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "mimir",
            // Distributed microservices + object storage — slow to become Ready.
            InstallTimeout = "20m0s",
            // Ingest storage needs a Kafka backend. Install the Strimzi operator, then
            // provision a Kafka cluster in the Messaging tab and point the Kafka Bootstrap
            // Address field below at its bootstrap service.
            Dependencies = ["strimzi-kafka-operator"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "mimir-version", Label = "Mimir Version",
                    YamlPath = "image.tag", Type = FormFieldType.Text,
                    DefaultValue = "3.1.2", Placeholder = "e.g. 3.1.2",
                    HelpText = "Grafana Mimir application image tag. Pinned by default; change to upgrade/downgrade."
                },
                new ComponentFormField
                {
                    Key = "kafka-address", Label = "Kafka Bootstrap Address",
                    YamlPath = "mimir.structuredConfig.ingest_storage.kafka.address", Type = FormFieldType.Text,
                    DefaultValue = "kafka-kafka-bootstrap.kafka.svc.cluster.local:9092",
                    HelpText = "host:port of the Kafka bootstrap service used by the ingest-storage write path. Defaults to the Apache Kafka Cluster component's service."
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "S3 Metrics Storage",
                    YamlPath = "mimir:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for long-term metric (block) storage. Leave empty and Mimir gets a small SeaweedFS of its own inside this release: one pod on one volume, with no copy anywhere else. That is enough to try Mimir out; metrics that must survive the loss of a volume belong in a bucket chosen here."
                },
                // Hidden secret fields — written by MimirService.WriteStorageHelmValuesAsync,
                // injected at install time via InjectSecretsIntoValuesAsync.
                new ComponentFormField
                {
                    Key = "mimir-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "mimir.structuredConfig.common.storage.s3.access_key_id", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "mimir-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "mimir-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "mimir.structuredConfig.common.storage.s3.secret_access_key", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "mimir-s3-secret-key", Hidden = true
                }
            ],
            DefaultValues = """
                # Grafana Mimir (mimir-distributed 6.x, ingest-storage architecture).
                # The write path buffers through Kafka, so the chart's own bundled Kafka
                # is disabled and Mimir points at the shared Apache Kafka Cluster component
                # instead.
                image:
                  tag: "3.1.2"

                # Use the shared Strimzi-managed Kafka, not the chart's demo single-node one.
                kafka:
                  enabled: false

                # The chart's own object storage is a bundled MinIO, and MinIO's images are no
                # longer published: on 2026-12-03 quay.io answered "no such manifest" for both
                # tags this chart pins, so with it switched on no pod of it can start. A Mimir
                # installed before that date still has `enabled: true` here in its own values
                # and keeps running from the image already on its node.
                minio:
                  enabled: false

                # What Mimir uses instead when no S3 storage link is chosen: one SeaweedFS pod
                # inside this release, rendered from extraObjects at the end of this file.
                # Choosing a storage link sets `enabled` to false, which removes the pod and
                # its Service; the volume is left for whoever wants the old blocks.
                #
                # There is one pod on one volume and no second copy of anything. The size
                # cannot be changed on an installed release (Kubernetes refuses to edit a
                # StatefulSet's volume template), so choose it before installing.
                objectStore:
                  enabled: true
                  image: chrislusf/seaweedfs:4.54
                  size: 20Gi
                  storageClass: ""
                  # Only for a Mimir that is being moved off the chart's MinIO with its blocks.
                  # While this is true and MinIO is still on, the store runs beside MinIO and a
                  # pod copies MinIO's buckets into it every five minutes. Mimir itself stays on
                  # MinIO until `minio.enabled` goes false. EntKube sets and clears this from the
                  # component's row on the cluster page.
                  copyFromMinio: false
                  copyImage: rclone/rclone:1.72.0

                # Mimir's configuration is rendered into one object, the bucket's secret key
                # included. The chart would make that a ConfigMap.
                configStorageType: Secret

                mimir:
                  structuredConfig:
                    ingest_storage:
                      enabled: true
                      kafka:
                        address: kafka-kafka-bootstrap.kafka.svc.cluster.local:9092
                        topic: mimir-ingest
                        auto_create_topic_enabled: true
                        auto_create_topic_default_partitions: 100
                    # The bundled store. EntKube generates its key, keeps it in the vault and
                    # adds access_key_id / secret_access_key here at install time; the store
                    # reads the same two values, so there is one key and it is in one place.
                    # The endpoint is the store's Service, which is named after the release.
                    common:
                      storage:
                        backend: s3
                        s3:
                          endpoint: mimir-objectstore:8333
                          bucket_name: mimir
                          insecure: true
                    # One bucket, three stores: Mimir refuses to start unless each has a prefix.
                    blocks_storage:
                      storage_prefix: blocks
                    ruler_storage:
                      storage_prefix: ruler
                    alertmanager_storage:
                      storage_prefix: alertmanager

                # The bundled object store. Each object is a template of its own and renders
                # nothing unless objectStore.enabled is true and the chart's MinIO is off, or a
                # copy out of that MinIO was asked for (objectStore.copyFromMinio).
                #
                # Only SeaweedFS's S3 port asks for a key. Its master, volume server and filer
                # are bound to loopback, which is enough because they share the pod. The S3
                # gateway's gRPC port (18333) cannot be bound separately and offers PutIdentity
                # to anyone who reaches it, so the NetworkPolicy admits the S3 port alone, and
                # only from this release's pods. On a CNI that does not enforce NetworkPolicy
                # (flannel, for one) that last protection is absent.
                #
                # Mimir checks that its bucket exists before it writes anything, and stops if it
                # does not. So the store's pod has a second container that creates the bucket
                # named in the configuration above and then idles; the pod is not ready, and the
                # Service sends it nothing, until the bucket is there.
                extraObjects:
                  - |
                    {{- if and ((.Values.objectStore).enabled) (or (not .Values.minio.enabled) ((.Values.objectStore).copyFromMinio)) }}
                    apiVersion: v1
                    kind: Secret
                    metadata:
                      name: {{ .Release.Name }}-objectstore
                      namespace: {{ .Release.Namespace }}
                      labels:
                        app.kubernetes.io/name: mimir-objectstore
                        app.kubernetes.io/instance: {{ .Release.Name }}
                    type: Opaque
                    stringData:
                      access-key: {{ required "The bundled object store needs mimir.structuredConfig.common.storage.s3.access_key_id; without a key it would accept anyone." ((((((.Values.mimir).structuredConfig).common).storage).s3).access_key_id) | quote }}
                      secret-key: {{ required "The bundled object store needs mimir.structuredConfig.common.storage.s3.secret_access_key; without a key it would accept anyone." ((((((.Values.mimir).structuredConfig).common).storage).s3).secret_access_key) | quote }}
                    {{- end }}
                  - |
                    {{- if and ((.Values.objectStore).enabled) (or (not .Values.minio.enabled) ((.Values.objectStore).copyFromMinio)) }}
                    apiVersion: v1
                    kind: Service
                    metadata:
                      name: {{ .Release.Name }}-objectstore
                      namespace: {{ .Release.Namespace }}
                      labels:
                        app.kubernetes.io/name: mimir-objectstore
                        app.kubernetes.io/instance: {{ .Release.Name }}
                    spec:
                      selector:
                        app.kubernetes.io/name: mimir-objectstore
                        app.kubernetes.io/instance: {{ .Release.Name }}
                      ports:
                        - name: s3
                          port: 8333
                          targetPort: s3
                    {{- end }}
                  - |
                    {{- if and ((.Values.objectStore).enabled) (or (not .Values.minio.enabled) ((.Values.objectStore).copyFromMinio)) }}
                    apiVersion: networking.k8s.io/v1
                    kind: NetworkPolicy
                    metadata:
                      name: {{ .Release.Name }}-objectstore
                      namespace: {{ .Release.Namespace }}
                      labels:
                        app.kubernetes.io/name: mimir-objectstore
                        app.kubernetes.io/instance: {{ .Release.Name }}
                    spec:
                      podSelector:
                        matchLabels:
                          app.kubernetes.io/name: mimir-objectstore
                          app.kubernetes.io/instance: {{ .Release.Name }}
                      policyTypes: ["Ingress"]
                      ingress:
                        - from:
                            - podSelector:
                                matchLabels:
                                  app.kubernetes.io/instance: {{ .Release.Name }}
                          ports:
                            - protocol: TCP
                              port: 8333
                    {{- end }}
                  - |
                    {{- if and ((.Values.objectStore).enabled) (or (not .Values.minio.enabled) ((.Values.objectStore).copyFromMinio)) }}
                    apiVersion: apps/v1
                    kind: StatefulSet
                    metadata:
                      name: {{ .Release.Name }}-objectstore
                      namespace: {{ .Release.Namespace }}
                      labels:
                        app.kubernetes.io/name: mimir-objectstore
                        app.kubernetes.io/instance: {{ .Release.Name }}
                    spec:
                      serviceName: {{ .Release.Name }}-objectstore
                      replicas: 1
                      selector:
                        matchLabels:
                          app.kubernetes.io/name: mimir-objectstore
                          app.kubernetes.io/instance: {{ .Release.Name }}
                      template:
                        metadata:
                          labels:
                            app.kubernetes.io/name: mimir-objectstore
                            app.kubernetes.io/instance: {{ .Release.Name }}
                          annotations:
                            entkube.io/key-checksum: {{ printf "%s:%s" ((((((.Values.mimir).structuredConfig).common).storage).s3).access_key_id) ((((((.Values.mimir).structuredConfig).common).storage).s3).secret_access_key) | sha256sum | quote }}
                        spec:
                          automountServiceAccountToken: false
                          securityContext:
                            runAsNonRoot: true
                            runAsUser: 1000
                            runAsGroup: 1000
                            fsGroup: 1000
                            seccompProfile:
                              type: RuntimeDefault
                          containers:
                            - name: seaweedfs
                              image: {{ .Values.objectStore.image | quote }}
                              args:
                                - server
                                - -dir=/data
                                - -ip=127.0.0.1
                                - -ip.bind=127.0.0.1
                                - -s3
                                - -s3.ip.bind=0.0.0.0
                                - -s3.port.iceberg=0
                                - -s3.port.lance=0
                                - -volume.max=0
                                - -master.volumeSizeLimitMB=1024
                              env:
                                - name: AWS_ACCESS_KEY_ID
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ .Release.Name }}-objectstore
                                      key: access-key
                                - name: AWS_SECRET_ACCESS_KEY
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ .Release.Name }}-objectstore
                                      key: secret-key
                                - name: WEED_MASTER_VOLUME_GROWTH_COPY_1
                                  value: "1"
                              ports:
                                - name: s3
                                  containerPort: 8333
                              readinessProbe:
                                tcpSocket:
                                  port: s3
                                periodSeconds: 5
                              resources:
                                requests:
                                  cpu: 100m
                                  memory: 128Mi
                                limits:
                                  memory: 1Gi
                              securityContext:
                                allowPrivilegeEscalation: false
                                readOnlyRootFilesystem: true
                                capabilities:
                                  drop: ["ALL"]
                              volumeMounts:
                                - name: data
                                  mountPath: /data
                                - name: tmp
                                  mountPath: /tmp
                            - name: bucket
                              image: {{ .Values.objectStore.image | quote }}
                              command: ["/bin/sh", "-c"]
                              args:
                                - |
                                  bucket={{ .Values.mimir.structuredConfig.common.storage.s3.bucket_name | quote }}
                                  until echo 's3.bucket.list' | weed shell -master=127.0.0.1:9333 2>/dev/null | grep -q "^  $bucket[[:space:]]"; do
                                    echo "s3.bucket.create -name $bucket" | weed shell -master=127.0.0.1:9333
                                    sleep 2
                                  done
                                  touch /tmp/bucket-ready
                                  echo "bucket $bucket is there"
                                  while true; do sleep 3600; done
                              env:
                                - name: HOME
                                  value: /tmp
                              readinessProbe:
                                exec:
                                  command: ["test", "-f", "/tmp/bucket-ready"]
                                periodSeconds: 5
                              resources:
                                requests:
                                  cpu: 10m
                                  memory: 32Mi
                                limits:
                                  memory: 256Mi
                              securityContext:
                                allowPrivilegeEscalation: false
                                readOnlyRootFilesystem: true
                                capabilities:
                                  drop: ["ALL"]
                              volumeMounts:
                                - name: tmp
                                  mountPath: /tmp
                          volumes:
                            - name: tmp
                              emptyDir: {}
                      volumeClaimTemplates:
                        - metadata:
                            name: data
                          spec:
                            accessModes: ["ReadWriteOnce"]
                            {{- with .Values.objectStore.storageClass }}
                            storageClassName: {{ . | quote }}
                            {{- end }}
                            resources:
                              requests:
                                storage: {{ .Values.objectStore.size | quote }}
                    {{- end }}
                  # The copier, for a Mimir on its way off the chart's MinIO. It lists both of
                  # MinIO's buckets every five minutes and copies into the store whatever is not
                  # there yet: blocks under blocks/, and the second bucket (rules and Alertmanager
                  # configuration together) under both ruler/ and alertmanager/, which is where
                  # Mimir will look for each once it has moved. It never deletes from the store.
                  # Every pass ends with one "entkube-copy" line, which EntKube reads before it
                  # lets anybody give MinIO up.
                  - |
                    {{- if and ((.Values.objectStore).enabled) .Values.minio.enabled ((.Values.objectStore).copyFromMinio) }}
                    apiVersion: apps/v1
                    kind: Deployment
                    metadata:
                      name: {{ .Release.Name }}-objectstore-copy
                      namespace: {{ .Release.Namespace }}
                      labels:
                        app.kubernetes.io/name: mimir-objectstore-copy
                        app.kubernetes.io/instance: {{ .Release.Name }}
                    spec:
                      replicas: 1
                      strategy:
                        type: Recreate
                      selector:
                        matchLabels:
                          app.kubernetes.io/name: mimir-objectstore-copy
                          app.kubernetes.io/instance: {{ .Release.Name }}
                      template:
                        metadata:
                          labels:
                            app.kubernetes.io/name: mimir-objectstore-copy
                            app.kubernetes.io/instance: {{ .Release.Name }}
                        spec:
                          automountServiceAccountToken: false
                          securityContext:
                            runAsNonRoot: true
                            runAsUser: 1000
                            runAsGroup: 1000
                            seccompProfile:
                              type: RuntimeDefault
                          containers:
                            - name: copy
                              image: {{ .Values.objectStore.copyImage | default "rclone/rclone:1.72.0" | quote }}
                              command: ["/bin/sh", "-c"]
                              args:
                                - |
                                  old={{ include "mimir.minioBucketPrefix" . | quote }}
                                  new={{ .Values.mimir.structuredConfig.common.storage.s3.bucket_name | quote }}
                                  count() { rclone size "$1" --json 2>/dev/null | sed -n 's/.*"count":\([0-9]*\).*/\1/p'; }
                                  pass=0
                                  while true; do
                                    pass=$((pass+1))
                                    failed=0
                                    rclone copy "minio:$old-tsdb" "store:$new/blocks" --checksum --s3-no-check-bucket --transfers 4 || failed=1
                                    rclone copy "minio:$old-ruler" "store:$new/ruler" --checksum --s3-no-check-bucket --transfers 4 || failed=1
                                    rclone copy "minio:$old-ruler" "store:$new/alertmanager" --checksum --s3-no-check-bucket --transfers 4 || failed=1
                                    echo "entkube-copy pass=$pass failed=$failed finished=$(date -u +%Y-%m-%dT%H:%M:%SZ) minio=$(count "minio:$old-tsdb") store=$(count "store:$new/blocks")"
                                    sleep 300
                                  done
                              env:
                                - name: HOME
                                  value: /tmp
                                - name: RCLONE_CONFIG
                                  value: /tmp/rclone.conf
                                - name: RCLONE_CONFIG_MINIO_TYPE
                                  value: s3
                                - name: RCLONE_CONFIG_MINIO_PROVIDER
                                  value: Minio
                                - name: RCLONE_CONFIG_MINIO_ENDPOINT
                                  value: http://{{ template "minio.fullname" .Subcharts.minio }}:{{ .Values.minio.service.port }}
                                - name: RCLONE_CONFIG_MINIO_ACCESS_KEY_ID
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ template "minio.fullname" .Subcharts.minio }}
                                      key: rootUser
                                - name: RCLONE_CONFIG_MINIO_SECRET_ACCESS_KEY
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ template "minio.fullname" .Subcharts.minio }}
                                      key: rootPassword
                                - name: RCLONE_CONFIG_STORE_TYPE
                                  value: s3
                                - name: RCLONE_CONFIG_STORE_PROVIDER
                                  value: SeaweedFS
                                - name: RCLONE_CONFIG_STORE_ENDPOINT
                                  value: http://{{ .Release.Name }}-objectstore:8333
                                - name: RCLONE_CONFIG_STORE_ACCESS_KEY_ID
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ .Release.Name }}-objectstore
                                      key: access-key
                                - name: RCLONE_CONFIG_STORE_SECRET_ACCESS_KEY
                                  valueFrom:
                                    secretKeyRef:
                                      name: {{ .Release.Name }}-objectstore
                                      key: secret-key
                              resources:
                                requests:
                                  cpu: 50m
                                  memory: 64Mi
                                limits:
                                  memory: 512Mi
                              securityContext:
                                allowPrivilegeEscalation: false
                                readOnlyRootFilesystem: true
                                capabilities:
                                  drop: ["ALL"]
                              volumeMounts:
                                - name: tmp
                                  mountPath: /tmp
                          volumes:
                            - name: tmp
                              emptyDir: {}
                    {{- end }}
                """
        },

        new CatalogEntry
        {
            Key = "tempo",
            DisplayName = "Grafana Tempo",
            Description = "Distributed tracing backend (microservices mode). Ingests spans via OTLP / Jaeger / Zipkin and stores them in object storage, queryable from Grafana by trace ID. Pairs with Grafana Alloy or the OpenTelemetry Collector as the trace pipeline. Note: the published chart tracks Tempo 2.9.x (classic distributor→ingester→S3); the Kafka-based 3.0 architecture is not yet in a released chart.",
            Icon = "bi-diagram-3",
            Category = "Monitoring",
            HelmRepoUrl = "https://grafana.github.io/helm-charts",
            HelmChartName = "tempo-distributed",
            HelmChartVersion = "1.61.3",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "tempo",
            // Distributed microservices + object storage — allow extra time to become Ready.
            InstallTimeout = "20m0s",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "tempo-version", Label = "Tempo Version",
                    YamlPath = "tempo.image.tag", Type = FormFieldType.Text,
                    DefaultValue = "2.9.0", Placeholder = "e.g. 2.9.0",
                    HelpText = "Grafana Tempo application image tag. Defaults to the chart's app version; change to upgrade/downgrade."
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "S3 Trace Storage",
                    YamlPath = "tempo:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for trace block storage. Strongly recommended — in microservices mode the components must share object storage; the local backend does not work across pods."
                },
                // Hidden secret fields — written by TempoService.WriteStorageHelmValuesAsync,
                // injected at install time via InjectSecretsIntoValuesAsync.
                new ComponentFormField
                {
                    Key = "tempo-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "storage.trace.s3.access_key", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "tempo-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "tempo-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "storage.trace.s3.secret_key", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "tempo-s3-secret-key", Hidden = true
                }
            ],
            DefaultValues = """
                # Grafana Tempo (tempo-distributed, microservices mode). Trace blocks live
                # in object storage — select an S3 storage link to configure storage.trace
                # (see TempoService.WriteStorageHelmValuesAsync). In distributed mode the
                # local backend can't be shared across pods, so S3 is effectively required.

                # Apply the restricted Pod Security baseline to all components. The chart's
                # global securityContext runs non-root but omits seccompProfile / the
                # container hardening that the "restricted" PSA level checks.
                global:
                  podSecurityContext:
                    runAsNonRoot: true
                    seccompProfile:
                      type: RuntimeDefault
                  securityContext:
                    allowPrivilegeEscalation: false
                    runAsNonRoot: true
                    capabilities:
                      drop:
                        - ALL
                    seccompProfile:
                      type: RuntimeDefault
                """
        },

        new CatalogEntry
        {
            Key = "grafana-alloy",
            DisplayName = "Grafana Alloy (Log Collector)",
            Description = "Node-level log collector. Runs as a DaemonSet, tails container logs on every node, and ships them to Loki tagged with namespace/pod/container labels so the EntKube log viewer can filter them. Required for the Operations → Logs view to show any data — Loki on its own only stores logs, it does not collect them.",
            Icon = "bi-arrow-down-up",
            Category = "Monitoring",
            HelmRepoUrl = "https://grafana.github.io/helm-charts",
            HelmChartName = "alloy",
            // Version intentionally unpinned (latest). The chart's value schema
            // (alloy.configMap.content, alloy.mounts.varlog) is stable across recent releases.
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "alloy",
            // Rolls out as a DaemonSet (one pod per node) and can be slow to become Ready on
            // busy/constrained clusters — give the --wait more headroom before failing.
            InstallTimeout = "30m0s",
            // Alloy ships logs to Loki — installing it before Loki exists is pointless.
            Dependencies = ["loki"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "alloy-version", Label = "Alloy Version",
                    YamlPath = "image.tag", Type = FormFieldType.Text,
                    DefaultValue = "v1.17.0", Placeholder = "e.g. v1.17.0",
                    HelpText = "Grafana Alloy image tag to run (tags are 'v'-prefixed). Pinned by default; change to upgrade/downgrade."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "alloy.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "50m", Placeholder = "e.g. 50m, 100m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "alloy.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                },
                new ComponentFormField
                {
                    Key = "cpu-limit", Label = "CPU Limit",
                    YamlPath = "alloy.resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "200m", Placeholder = "e.g. 200m, 500m",
                    HelpText = "Required on clusters that enforce a LimitRange — pods without limits are rejected."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "alloy.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi",
                    HelpText = "Hard memory cap. Keep comfortably above the request to avoid OOMKills under log bursts."
                }
            ],
            // The Alloy pipeline below discovers every pod, relabels Kubernetes
            // metadata into the EXACT Loki stream labels the UI queries on
            // (namespace, pod, container), tails the on-disk CRI logs under
            // /var/log/pods, and pushes to the in-cluster Loki gateway.
            //
            // The push URL targets the default Loki release (release "loki" in
            // "monitoring", which is this catalog's Loki default). If Loki was
            // installed under a different name/namespace, edit loki.write below.
            DefaultValues = """
                image:
                  # Grafana Alloy application image tag to run. Pinned here; also
                  # editable via the "Alloy Version" form field.
                  tag: v1.17.0

                controller:
                  type: daemonset

                alloy:
                  mounts:
                    # Mount host /var/log so Alloy can read /var/log/pods/*.
                    varlog: true
                  resources:
                    requests:
                      cpu: 50m
                      memory: 128Mi
                    limits:
                      cpu: 200m
                      memory: 256Mi
                  configMap:
                    content: |-
                      discovery.kubernetes "pods" {
                        role = "pod"
                      }

                      discovery.relabel "pod_logs" {
                        targets = discovery.kubernetes.pods.targets

                        rule {
                          source_labels = ["__meta_kubernetes_namespace"]
                          target_label  = "namespace"
                        }
                        rule {
                          source_labels = ["__meta_kubernetes_pod_name"]
                          target_label  = "pod"
                        }
                        rule {
                          source_labels = ["__meta_kubernetes_pod_container_name"]
                          target_label  = "container"
                        }
                        rule {
                          source_labels = ["__meta_kubernetes_pod_label_app_kubernetes_io_name"]
                          target_label  = "app"
                        }
                        rule {
                          source_labels = ["__meta_kubernetes_node_name"]
                          target_label  = "node"
                        }
                        // Build the on-disk log path: /var/log/pods/<ns>_<pod>_<uid>/<container>/*.log
                        rule {
                          source_labels = ["__meta_kubernetes_pod_uid", "__meta_kubernetes_pod_container_name"]
                          separator     = "/"
                          action        = "replace"
                          replacement   = "/var/log/pods/*$1/*.log"
                          target_label  = "__path__"
                        }
                      }

                      local.file_match "pod_logs" {
                        path_targets = discovery.relabel.pod_logs.output
                      }

                      loki.source.file "pod_logs" {
                        targets    = local.file_match.pod_logs.targets
                        forward_to = [loki.process.default.receiver]
                      }

                      loki.process "default" {
                        // Parse the containerd/CRI-O log envelope (timestamp, stream, flags).
                        stage.cri {}
                        forward_to = [loki.write.default.receiver]
                      }

                      loki.write "default" {
                        endpoint {
                          url = "http://loki-gateway.monitoring.svc.cluster.local/loki/api/v1/push"
                        }
                      }
                """
        },

        new CatalogEntry
        {
            Key = "otel-collector",
            DisplayName = "EntKube Telemetry Collector",
            Description = "Node-level telemetry collector built on the OpenTelemetry Collector (Apache 2.0). Runs as a DaemonSet, tails container logs on every node, and ships them to EntKube over OTLP/JSON (Bearer-authenticated with a per-cluster ingest token) — no Loki required. EntKube indexes them into segments on its own disk and seals those into the object storage you assign, offloading the oldest first as that disk fills, so one place holds every cluster's logs and traces and one query answers across them. Also exposes OTLP receivers (4317/4318) so instrumented apps can send traces to the same place. For a Loki-backed setup instead, use Grafana Alloy.",
            Icon = "bi-arrow-down-up",
            Category = "Monitoring",
            HelmRepoUrl = "https://open-telemetry.github.io/opentelemetry-helm-charts",
            HelmChartName = "opentelemetry-collector",
            // Version intentionally unpinned (latest tested). The value schema
            // (mode, presets.logsCollection, config.*) is stable across recent releases.
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "otel-collector",
            // DaemonSet rollout (one pod per node) can be slow on busy clusters — give --wait headroom.
            InstallTimeout = "30m0s",
            // No dependency any more: the destination is the management plane, which exists before any
            // component does. This used to require the in-cluster indexer, so that a collector could not
            // be installed with nowhere to ship — that was the right guard while the cluster held its own
            // telemetry, and it is wrong now that EntKube holds it again.
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "image-tag", Label = "Collector Version",
                    YamlPath = "image.tag", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "e.g. 0.119.0 (blank = chart default)",
                    HelpText = "opentelemetry-collector-contrib image tag. Leave blank to use the chart's tested default; set to pin/upgrade."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "50m", Placeholder = "e.g. 50m, 100m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                },
                new ComponentFormField
                {
                    Key = "cpu-limit", Label = "CPU Limit",
                    YamlPath = "resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "200m", Placeholder = "e.g. 200m, 500m",
                    HelpText = "Required on clusters that enforce a LimitRange — pods without limits are rejected."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi",
                    HelpText = "The memory_limiter processor sheds load at ~80% of this ceiling; keep it well above the request and raise to 1Gi+ on high-throughput nodes."
                },
                new ComponentFormField
                {
                    Key = "ingest-endpoint", Label = "Telemetry Ingest URL",
                    YamlPath = "config.exporters.otlphttp/entkube.endpoint", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "https://entkube.example.com/ingest/otlp",
                    HelpText = "Where this collector ships logs and traces (ending in /ingest/otlp — the collector appends /v1/logs and /v1/traces). Filled in automatically from Telemetry:PublicIngestUrl, the address this EntKube is reachable at from your clusters. Point it somewhere else only if you run your own OTLP endpoint."
                },
                new ComponentFormField
                {
                    Key = "ingest-token", Label = "Ingest Token",
                    YamlPath = "config.extensions.bearertokenauth.token", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "otel-ingest-token",
                    HelpText = "Per-cluster token, sent as a Bearer token. EntKube validates it and takes the (tenant, cluster) pair from it rather than from the payload, so a collector cannot write into another cluster's telemetry. Filled in automatically; stored encrypted in the vault and injected at install."
                }
            ],
            // DaemonSet. The contrib image is required for the filelog receiver + k8sattributes
            // processor; when overriding image.repository to contrib you MUST also set command.name
            // to otelcol-contrib or the pod won't start.
            //
            // presets.logsCollection wires the filelog receiver (with the `container` operator that
            // parses the CRI envelope and extracts k8s.namespace.name/k8s.pod.name/k8s.container.name
            // from the log path) AND the hostPath mounts for /var/log/pods.
            // presets.kubernetesAttributes creates the ClusterRole/RBAC + k8sattributes processor.
            //
            // The resource/short-labels processor aliases the long k8s.* resource attributes to
            // short names; the EntKube ingest reads k8s.namespace.name/pod/container primarily and
            // falls back to these. The bearertokenauth extension adds "Authorization: Bearer <token>"
            // to every export request; the token is injected from the vault at install time
            // (config.extensions.bearertokenauth.token, from the "Ingest Token" field).
            DefaultValues = """
                mode: daemonset

                # Pin a stable, predictable resource/Service name. Without this the chart
                # derives "<release>-opentelemetry-collector", so the in-cluster OTLP
                # Service would be otel-collector-opentelemetry-collector — awkward to
                # reference. Fixing it to "otel-collector" gives a clean OTLP endpoint
                # (otel-collector.<ns>.svc:4317/:4318) for the eBPF tracer and for any
                # app you instrument directly.
                fullnameOverride: otel-collector

                # CRITICAL: in daemonset mode the chart does NOT create a Service by
                # default (serviceEnabled helper: daemonset + unset => false), so nothing
                # would expose the OTLP receiver as a stable ClusterIP. Force it on so the
                # otlp (4317) / otlp-http (4318) ports are reachable at otel-collector.<ns>
                # for the eBPF tracer and instrumented apps. (Each pod also keeps its
                # hostPort 4317/4318 for node-local delivery.)
                service:
                  enabled: true

                image:
                  repository: otel/opentelemetry-collector-contrib
                command:
                  name: otelcol-contrib

                # NB no GOMEMLIMIT here: this chart already derives one from resources.limits.memory
                # (80% of it) and sets it on the container. Adding our own produced a duplicate env var
                # AND froze the value, so raising the memory limit would no longer raise the Go heap's
                # ceiling with it. The eBPF component needs the equivalent set by hand; this one does not.

                # The chart opens a hostPort per receiver it ships, on every node. We use OTLP; Jaeger
                # and Zipkin are three more listening ports on every node in the cluster, for protocols
                # nothing here speaks.
                ports:
                  jaeger-compact:
                    enabled: false
                  jaeger-grpc:
                    enabled: false
                  jaeger-thrift:
                    enabled: false
                  zipkin:
                    enabled: false

                presets:
                  logsCollection:
                    enabled: true
                    includeCollectorLogs: false
                    # Container-runtime partial-line splits (a multi-line app log chopped by containerd)
                    # are already recombined by the preset's `container` operator. For APP-level
                    # multi-line (e.g. stack traces the app writes as separate lines), add a `recombine`
                    # operator under config.receivers.filelog.operators keyed on your log-start pattern —
                    # it's log-format-specific, so it's intentionally not a default.
                  kubernetesAttributes:
                    enabled: true

                resources:
                  requests:
                    cpu: 50m
                    memory: 256Mi
                  limits:
                    cpu: 200m
                    # Log-tailing DaemonSet: memory scales with log throughput and OTLP
                    # ingest volume. Paired with the memory_limiter processor below, which
                    # sheds load at ~80% of this ceiling instead of letting the batch queue
                    # grow until the kubelet OOMKills the pod. Raise both together on busy
                    # nodes (1Gi+).
                    memory: 512Mi

                # Host directory for the filelog receiver's read checkpoints. Without a
                # persisted offset store the receiver keeps them in memory only, so every
                # collector restart (upgrade, OOMKill, node drain, DaemonSet rollout) forgets
                # where it was. Combined with the chart preset's `start_at: end` that silently
                # skips everything written while the collector was down — a long-running pod
                # that logs infrequently then shows NOTHING, while a freshly created pod looks
                # fine because its log file is new. See config.extensions.file_storage below.
                extraVolumes:
                  - name: filelog-checkpoints
                    hostPath:
                      path: /var/lib/otelcol/filelog
                      type: DirectoryOrCreate
                extraVolumeMounts:
                  - name: filelog-checkpoints
                    mountPath: /var/lib/otelcol/filelog

                # The kubelet creates a DirectoryOrCreate hostPath as root:root 0755, but the
                # collector image runs as UID 10001, so it could not write its checkpoint DB —
                # the file_storage extension would fail at startup and crashloop the whole
                # DaemonSet. fsGroup does not apply to hostPath volumes, so hand the directory
                # over with a root init container instead of running the collector as root.
                # 10001 is the contrib image's built-in user; keep in sync if that changes.
                initContainers:
                  - name: init-filelog-checkpoints
                    image: busybox:1.37
                    command:
                      - sh
                      - -c
                      - chown -R 10001:10001 /var/lib/otelcol/filelog
                    securityContext:
                      runAsUser: 0
                    volumeMounts:
                      - name: filelog-checkpoints
                        mountPath: /var/lib/otelcol/filelog

                config:
                  extensions:
                    # Liveness/readiness endpoint. The chart ships this by default and wires its
                    # probes to port 13133, but because we override service.extensions below (and Helm
                    # REPLACES lists rather than appending), we must re-declare it here and include it
                    # in service.extensions — otherwise the chart's NOTES.txt guard aborts the install
                    # with "requires the health_check extension ... to be included in the extension list".
                    health_check:
                      endpoint: ${env:MY_POD_IP}:13133
                    # Bearer auth for the exporter. Token is replaced at install by the vault-stored
                    # per-cluster ingest token (see the "Ingest Token" form field).
                    bearertokenauth:
                      scheme: "Bearer"
                      token: "REPLACE_WITH_INGEST_TOKEN"
                    # Persists the filelog receiver's per-file read offsets to the host volume
                    # mounted above, so a collector restart resumes exactly where it stopped
                    # instead of jumping to the end of every file and dropping the gap.
                    file_storage/filelog:
                      directory: /var/lib/otelcol/filelog
                      # The hostPath mount + init container already provide the directory with
                      # the right owner; the collector cannot mkdir under a root-owned parent.
                      create_directory: false

                  receivers:
                    # Explicit nulls, because config is a MAP MERGE and omission is not removal: the
                    # chart ships jaeger, zipkin and a self-scraping prometheus receiver in its defaults,
                    # and a values file that simply doesn't mention them keeps every one. Each is a
                    # listener held open on every node for a protocol this platform does not use.
                    jaeger: null
                    zipkin: null
                    prometheus: null
                    # The chart preset builds the filelog receiver (include globs, container
                    # parser, hostPath mounts); these two keys are merged into it.
                    #
                    # storage: checkpoints survive restarts (see the extension above).
                    # start_at: beginning — on FIRST sight of a log file, read it from the top
                    # rather than the preset's `end`. Without this, pods that were already
                    # running when the collector started contribute no history at all. Offsets
                    # are checkpointed from then on, so this is a one-time backfill per file,
                    # not a re-read on every restart. Expect an ingest burst on install.
                    filelog:
                      storage: file_storage/filelog
                      start_at: beginning
                    # Accept traces/metrics/logs from instrumented apps now so Phase 3 needs no redeploy.
                    otlp:
                      protocols:
                        grpc:
                          endpoint: 0.0.0.0:4317
                        http:
                          endpoint: 0.0.0.0:4318

                  processors:
                    # Backpressure guard — MUST be first in every pipeline. Checks heap against
                    # the container's cgroup memory limit and, above spike/limit thresholds,
                    # starts refusing new data (receivers return retryable errors) so the
                    # collector sheds load gracefully instead of being OOMKilled by the kubelet.
                    # Percentages track the resources.limits.memory ceiling above, so raising
                    # that limit scales these automatically.
                    memory_limiter:
                      check_interval: 1s
                      limit_percentage: 80
                      spike_limit_percentage: 25
                    # Enrich with node name + the app.kubernetes.io/name pod label.
                    k8sattributes:
                      extract:
                        metadata:
                          - k8s.namespace.name
                          - k8s.pod.name
                          - k8s.container.name
                          - k8s.node.name
                        labels:
                          - tag_name: app.kubernetes.io/name
                            key: app.kubernetes.io/name
                            from: pod
                    # Bounded batching, stated rather than inherited. The chart's default batch
                    # processor sends 8192 records at a time, and the exporter's default queue holds
                    # 1000 batches — together up to eight MILLION records resident in memory when the
                    # destination is unavailable. That is not a queue, it is an unbounded buffer with a
                    # large number written next to it, and it is how a collector reaches its memory limit
                    # while the indexer downstream is refusing writes.
                    batch:
                      send_batch_size: 1024
                      send_batch_max_size: 2048
                      timeout: 5s
                    # Alias long OTel resource attributes -> short names (ingest fallback).
                    resource/short-labels:
                      attributes:
                        - { action: insert, key: namespace, from_attribute: k8s.namespace.name }
                        - { action: insert, key: pod,       from_attribute: k8s.pod.name }
                        - { action: insert, key: container, from_attribute: k8s.container.name }
                        - { action: insert, key: node,      from_attribute: k8s.node.name }
                        - { action: insert, key: app,       from_attribute: app.kubernetes.io/name }

                  exporters:
                    # Same reason as the receivers above: the chart's default `debug` exporter is what
                    # the inherited metrics pipeline writes to, and leaving it declared invites the
                    # pipeline back. Every batch it prints is also a log line this collector then tails.
                    debug: null
                    # EntKube native telemetry ingest. JSON encoding (no protobuf dep on the ingest
                    # side); gzip is applied by default. The base endpoint is set via the "EntKube
                    # Ingest URL" field; the otlphttp exporter appends /v1/logs and /v1/traces. Auth via
                    # the bearertokenauth extension above.
                    otlphttp/entkube:
                      endpoint: https://REPLACE_WITH_ENTKUBE_URL/ingest/otlp
                      encoding: json
                      auth:
                        authenticator: bearertokenauth
                      timeout: 30s
                      # A BOUNDED queue, and the bound is the point.
                      #
                      # When the destination cannot accept writes — the indexer's volume is full, the
                      # ingest URL is wrong, the network is out — it answers 5xx, and a collector retries
                      # 5xx while buffering everything behind it. With the defaults that buffer grows
                      # until the kubelet OOM-kills the pod, which loses the queue anyway AND the
                      # filelog reader's place, so the outage costs strictly more than the data it was
                      # trying to protect.
                      #
                      # 32 batches of at most 2048 records is tens of megabytes, sized to sit far inside
                      # the 512Mi limit above with the rest of the collector's working set. Past that,
                      # new data is refused at the receiver and the oldest is dropped: losing some logs
                      # during a downstream outage is a far better outcome than losing the collector.
                      sending_queue:
                        enabled: true
                        num_consumers: 4
                        queue_size: 32
                      # Retry, but give up. Unbounded retry is what keeps a queue full forever: the
                      # elapsed cap means a batch that cannot be delivered within a few minutes is
                      # dropped, freeing its memory for data that still can be.
                      retry_on_failure:
                        enabled: true
                        initial_interval: 5s
                        max_interval: 30s
                        max_elapsed_time: 120s

                  service:
                    extensions: [health_check, bearertokenauth, file_storage/filelog]
                    pipelines:
                      logs:
                        receivers: [filelog, otlp]
                        processors: [memory_limiter, k8sattributes, resource/short-labels, batch]
                        exporters: [otlphttp/entkube]
                      # Traces from instrumented apps (OTLP receiver) → the in-cluster indexer.
                      traces:
                        receivers: [otlp]
                        processors: [memory_limiter, k8sattributes, batch]
                        exporters: [otlphttp/entkube]
                      # No metrics pipeline — and saying so is not enough, which is the point of this
                      # line. `pipelines` is a map, so declaring logs and traces LEAVES the chart's own
                      # metrics pipeline in place: otlp + a self-scrape every 10s, through
                      # k8sattributes and batch, into the debug exporter — i.e. held in memory, then
                      # printed to stdout, for nobody. `null` is how a map merge deletes a key.
                      # EntKube has no native metrics ingest; app and host metrics go to Prometheus.
                      metrics: null
                """
        },

        new CatalogEntry
        {
            Key = "otel-ebpf",
            DisplayName = "EntKube Trace Auto-Instrumentation (eBPF)",
            Description = "Zero-code distributed tracing. Runs the OpenTelemetry eBPF Instrumentation (OBI) — the vendor-neutral, Apache-2.0 upstream of Grafana Beyla, donated to OpenTelemetry — as a privileged DaemonSet that uses eBPF to synthesize HTTP/gRPC/SQL spans and RED metrics for EVERY workload on the node without touching application code or requiring a service mesh. Traces go over OTLP to the EntKube Telemetry Collector, which enriches and forwards them to the native store, so the Traces view populates automatically. HTTP/gRPC/SQL RED metrics (request rate, errors, latency) go to the cluster's own Prometheus — only on a cluster where kube-prometheus-stack is installed, which is detected on every apply: re-apply this component after installing Prometheus. Requires the EntKube Telemetry Collector. Linux kernel 5.8+ (5.17+ for network-level distributed-trace context propagation); note eBPF-only traces are best-effort across TLS/L7/multi-node hops — pair with SDK instrumentation on boundary services for guaranteed end-to-end context.",
            Icon = "bi-diagram-3-fill",
            Category = "Monitoring",
            HelmRepoUrl = "https://open-telemetry.github.io/opentelemetry-helm-charts",
            HelmChartName = "opentelemetry-ebpf-instrumentation",
            // 0.16.4 ships OBI v1.0.0 (its appVersion, and the image tag a blank `image.tag` gets).
            // Pinned because the chart's config surface moves under it: 0.14.0 made Config v2 the
            // default for an EMPTY config.data and kept v1 only for non-empty data without the
            // `extensions.obi.version: "2.0"` marker — which is what every values document below
            // is, so every key here is a v1 key (templates/_helpers.tpl, obi.configData). Its
            // values.schema.json also refuses unknown top-level keys, so nothing EntKube-private
            // can ride along in the values. The chart provisions the DaemonSet securityContext
            // (CAP_BPF/PERFMON/SYS_PTRACE/NET_RAW), hostPID, ServiceAccount + RBAC, and the K8s
            // metadata cache — the fragile eBPF plumbing we would otherwise hand-roll.
            HelmChartVersion = "0.16.4",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "otel-ebpf",
            // DaemonSet rollout (one pod per node) — give --wait headroom.
            InstallTimeout = "15m0s",
            // Ships spans to the collector's in-cluster OTLP receiver, so the collector must
            // exist first. It carries the EntKube ingest token; OBI needs no token itself.
            Dependencies = ["otel-collector"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "image-tag", Label = "OBI Version",
                    YamlPath = "image.tag", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "e.g. v1.0.0 (blank = the chart's appVersion)",
                    HelpText = "opentelemetry-ebpf-instrumentation image tag, with the leading v (the image is tagged v1.0.0, not 1.0.0). Leave blank to run the version the pinned chart was released with — chart 0.16.4 ships OBI v1.0.0. Pin a tag only to hold the agent back or forward independently of the chart; avoid 'main'."
                },
                new ComponentFormField
                {
                    Key = "traces-endpoint", Label = "Collector OTLP Endpoint",
                    YamlPath = "config.data.otel_traces_export.endpoint", Type = FormFieldType.Text,
                    DefaultValue = "http://otel-collector.monitoring:4317",
                    Placeholder = "http://otel-collector.monitoring:4317",
                    HelpText = "OTLP gRPC endpoint of the EntKube Telemetry Collector (the collector's Service, pinned to name 'otel-collector'). Change only if the collector runs in another namespace. Metrics are sent to the same host:port."
                },
                // The OBI agent DaemonSet. The chart ships `resources: {}`, which makes the pod
                // BestEffort: invisible to the scheduler and first to be killed under node memory
                // pressure — on a tracing agent that means silently losing spans for a whole node.
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 200m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                },
                new ComponentFormField
                {
                    Key = "cpu-limit", Label = "CPU Limit",
                    YamlPath = "resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "500m", Placeholder = "e.g. 500m, 1",
                    HelpText = "eBPF probe overhead scales with request rate on the node. Required on clusters that enforce a LimitRange."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "1Gi", Placeholder = "e.g. 1Gi, 2Gi",
                    HelpText = "Budget roughly 20–30Mi per instrumented process, plus ~100Mi of agent baseline — so this tracks pod density on the node, not traffic. If it OOMKills, narrowing what is instrumented (the exclusions below) buys far more than raising the ceiling."
                },
                // The two settings that decide whether this fits in a node's memory at all: the Go
                // heap's own ceiling, and the size of the eBPF maps the kernel charges to this pod.
                new ComponentFormField
                {
                    Key = "go-mem-limit", Label = "Go Heap Soft Limit",
                    YamlPath = "env.GOMEMLIMIT", Type = FormFieldType.Text,
                    DefaultValue = "700MiB", Placeholder = "e.g. 700MiB, 1500MiB",
                    HelpText = "Keep at roughly 70% of the memory limit above. Without it Go lets the heap grow to twice the live set before collecting, and under a container limit that is not a GC pause — it is an OOMKill. The remaining 30% is for the eBPF maps, which live in kernel memory and are charged to this pod's cgroup where the Go runtime cannot see or free them."
                },
                new ComponentFormField
                {
                    Key = "exporter-log-level", Label = "Exporter Log Level",
                    YamlPath = "config.data.otel_traces_export.otel_sdk_log_level", Type = FormFieldType.Select,
                    DefaultValue = "error",
                    Options = ["error", "warn", "info", "debug"],
                    HelpText = "How loudly OBI's OTLP exporter reports its own failures. Upstream leaves this OFF, which is why an agent that cannot reach the collector looks exactly like a cluster with no traffic — it keeps logging every process it instruments while nothing is delivered. Keep at `error`. Raise to `debug` only while diagnosing an empty Traces view; upstream warns it prints gigabytes."
                },
                new ComponentFormField
                {
                    Key = "context-propagation", Label = "Context Propagation",
                    YamlPath = "config.data.ebpf.context_propagation", Type = FormFieldType.Select,
                    DefaultValue = "headers",
                    Options = ["headers", "all", "ip", "disabled"],
                    HelpText = "`headers` propagates trace context in HTTP headers. `all` adds the TCP/packet-level path, which attaches traffic-control and socket programs to EVERY socket on the node and costs memory per connection across all of them — it buys context across TLS between OBI-instrumented services, and needs kernel 5.17+. This is editable because it is the single most expensive setting here and the one an existing install is most likely to have on: `all` was the default EntKube shipped before 2026-09-10, and a value already in a component's stored values is never rewritten behind the operator's back."
                },
                new ComponentFormField
                {
                    Key = "metrics-endpoint", Label = "OTLP Metrics Endpoint (blank = off)",
                    YamlPath = "config.data.otel_metrics_export.endpoint", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "blank — the collector has no metrics pipeline",
                    HelpText = "Leave blank. The EntKube Telemetry Collector deliberately has no metrics pipeline (EntKube has no native metrics ingest — app and host metrics go to Prometheus), so anything sent here is aggregated in OBI's heap for the whole export interval and then refused at the far end. Installs made before 2026-09-10 have this pointing at the collector; clearing it is a straight memory saving with nothing lost."
                },
                new ComponentFormField
                {
                    Key = "bpf-map-scale", Label = "eBPF Map Scale Factor",
                    YamlPath = "config.data.ebpf.maps_config.global_scale_factor", Type = FormFieldType.Number,
                    DefaultValue = "-1",
                    HelpText = "Powers of two applied to every eBPF map size: -1 halves them, -2 quarters them, 0 is upstream's default, and the valid range is -3..3. Maps are preallocated, so this is a direct and deterministic cut in the kernel memory charged to the pod. Too small shows up as dropped events under load, not as wrong data."
                },
                // RED metrics follow the cluster, not a toggle: on every apply EntKube asks Catalog
                // whether kube-prometheus-stack is installed here (YamlFormMerger
                // .EnableObiPrometheusMetrics / KeepObiPrometheusMetricsOff). There used to be a
                // "Create ServiceMonitor" toggle beside this field. It never worked — the chart
                // renders a ServiceMonitor only when `service.enabled` is ALSO true, and nothing set
                // that — and it is gone because the ServiceMonitor is not a separate decision: with
                // Prometheus present a port without one is memory nobody reads, and without
                // Prometheus one fails the whole release (no kind ServiceMonitor). So the port is the
                // one knob, and the apply step derives the Service and ServiceMonitor from it.
                new ComponentFormField
                {
                    Key = "prometheus-port", Label = "HTTP Metrics Port",
                    YamlPath = "config.data.prometheus_export.port", Type = FormFieldType.Number,
                    DefaultValue = "9090",
                    HelpText = "Where OBI serves per-workload HTTP/gRPC/SQL request rate, error and latency metrics for the cluster's Prometheus. Takes effect only on a cluster where kube-prometheus-stack is installed: there EntKube also creates the Service and ServiceMonitor that make Prometheus scrape it. On a cluster without Prometheus it is forced to 0 at apply time — OBI evicts expired series only when scraped, so an unscraped endpoint grows for ever. OBI runs on the host network, so this port is opened on every node; change it only if 9090 is taken there. 0 means the default (9090): components registered before 2026-11-24 stored 0 here as a bound for an endpoint nothing scraped, so EntKube treats it as not chosen."
                },
                new ComponentFormField
                {
                    Key = "route-cardinality", Label = "Max Route Cardinality",
                    YamlPath = "config.data.routes.max_path_segment_cardinality", Type = FormFieldType.Number,
                    DefaultValue = "10",
                    HelpText = "Distinct values kept per URL path segment per service before the rest collapse into the wildcard. This is what bounds the RED metrics above: OBI's own route decorator is a heuristic that collapses only the segments that LOOK like ids, so a path built like a directory tree (/org/repo/tree/branch) stays unique forever and every variant becomes another live series. 0 removes the cap."
                },
                // The Kubernetes metadata cache Deployment (k8sCache.replicas is 1 below), which
                // holds cluster object metadata and so scales with cluster size, not node size.
                new ComponentFormField
                {
                    Key = "cache-cpu-request", Label = "Metadata Cache CPU Request",
                    YamlPath = "k8sCache.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "50m", Placeholder = "e.g. 50m, 100m"
                },
                new ComponentFormField
                {
                    Key = "cache-memory-request", Label = "Metadata Cache Memory Request",
                    YamlPath = "k8sCache.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                },
                new ComponentFormField
                {
                    Key = "cache-cpu-limit", Label = "Metadata Cache CPU Limit",
                    YamlPath = "k8sCache.resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "200m", Placeholder = "e.g. 200m, 500m"
                },
                new ComponentFormField
                {
                    Key = "cache-memory-limit", Label = "Metadata Cache Memory Limit",
                    YamlPath = "k8sCache.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi",
                    HelpText = "Tracks the number of pods/services/nodes in the cluster. Raise on large clusters; the cache going OOM costs every span its Kubernetes attributes."
                }
            ],
            // OBI config lives under the chart's config.data block. CRITICAL: the chart's
            // OWN default config.data sets otel_traces_export.endpoint=http://${HOST_IP}:4317
            // (per-node host IP). Because config.data is a map-merge, we MUST override those
            // exact export paths here — the EntKube collector is a ClusterIP Service, not a
            // hostPort, so the chart default would silently ship spans into the void. The
            // chart already defaults securityContext.privileged=true, RBAC, and ServiceAccount.
            // On memory, which is what decides whether this component is deployable at all:
            // OBI's cost is per INSTRUMENTED PROCESS (roughly 20-30Mi each), not per request. It
            // is also split across two budgets the pod's single limit has to cover — the Go heap,
            // and the eBPF maps, which are kernel memory charged to this pod's cgroup since Linux
            // 5.11 and which the Go runtime can neither see nor release. Every default below is
            // chosen to keep both inside one node-sized budget rather than to maximise coverage.
            DefaultValues = """
                # The chart defaults to `resources: {}` for both workloads, which leaves them
                # BestEffort — unschedulable-aware and first to be evicted under node pressure.
                # Both get explicit values instead; the form fields above edit these paths.
                resources:
                  requests:
                    cpu: 100m
                    memory: 256Mi
                  limits:
                    cpu: 500m
                    # Roughly 20-30Mi per instrumented process plus the agent's baseline, so this
                    # tracks pod density on the node. The exclusions below are what keep it here.
                    memory: 1Gi

                # Go's default is to let the heap reach twice the live set before collecting. Under
                # a container memory limit that is not a pause, it is an OOMKill — and the classic
                # shape of it is a pod dying at 1Gi with a 300Mi live heap. GOMEMLIMIT makes the
                # container's ceiling the collector's target instead. It is deliberately well below
                # limits.memory: the rest of that budget belongs to the eBPF maps, which are kernel
                # memory charged to this cgroup and invisible to the Go runtime.
                env:
                  GOMEMLIMIT: "700MiB"
                  # Collect at 50% heap growth rather than 100%. More GC cycles, roughly half the
                  # peak — the right trade on an agent, which is not the workload being measured.
                  GOGC: "50"

                # Enable the in-cluster K8s metadata cache (decorates spans/metrics with
                # namespace/pod/deployment). Chart default is 0 (disabled).
                k8sCache:
                  replicas: 1
                  env:
                    GOMEMLIMIT: "350MiB"
                  # Scales with the number of objects in the CLUSTER, not with node size.
                  resources:
                    requests:
                      cpu: 50m
                      memory: 128Mi
                    limits:
                      cpu: 200m
                      memory: 512Mi

                config:
                  data:
                    discovery:
                      # Auto-discover across all namespaces — but only processes inside containers,
                      # and not the platform's own. A node runs kubelet, containerd, systemd, the
                      # CNI and the CSI drivers; instrumenting them costs a full per-process budget
                      # each and produces spans nobody reads. OBI's own default exclusions already
                      # cover kube-system, cert-manager and monitoring, so this list adds the rest
                      # of a typical EntKube platform. Delete an entry to instrument that namespace.
                      instrument:
                        - k8s_namespace: "*"
                          containers_only: true
                      exclude_instrument:
                        - k8s_namespace: istio-system
                        - k8s_namespace: kube-public
                        - k8s_namespace: vault
                        - k8s_namespace: longhorn-system
                        - k8s_namespace: rook-ceph
                        - k8s_namespace: velero
                        - k8s_namespace: harbor
                      exclude_otel_instrumented_services: true
                    # Decorate telemetry with Kubernetes resource attributes.
                    attributes:
                      kubernetes:
                        enable: true
                    ebpf:
                      # Halve every eBPF map. The maps are PREALLOCATED at their maximum size when
                      # the programs load, per instrumented executable, and that allocation is
                      # charged to this pod — so it is paid whether or not the traffic ever arrives.
                      # Range -3..3, each step a power of two. Overshooting shows up as dropped
                      # events under peak load, never as incorrect spans; raise toward 0 if the
                      # agent reports drops on a busy node.
                      maps_config:
                        global_scale_factor: -1
                      # Header-based propagation only. `all` adds the TCP/packet-level path, which
                      # attaches traffic-control and socket programs to every socket on the node
                      # and needs kernel 5.17+; it buys context across TLS between OBI-instrumented
                      # services, at a per-connection memory cost on all of them. Set it back to
                      # `all` on a cluster that genuinely needs that and can afford it.
                      context_propagation: headers
                    # OTLP metrics off, said out loud: config.data is a map merge, so the chart's own
                    # default — an OTLP metrics endpoint at ${HOST_IP}:4318 — survives simply
                    # omitting it, and the EntKube collector has no metrics pipeline to receive them.
                    otel_metrics_export:
                      endpoint: ""
                    # RED metrics go to the cluster's Prometheus instead, and ONLY where there is
                    # one. 9090 is the port they are served on when kube-prometheus-stack is
                    # installed on the cluster; the apply step (EnableObiPrometheusMetrics) then
                    # adds the Service and ServiceMonitor, the protocol list, the RED-only feature
                    # set and the relabelling. On a cluster without Prometheus the apply step forces
                    # this to 0 (KeepObiPrometheusMetricsOff): OBI evicts expired series only inside
                    # a scrape, so an endpoint nothing scrapes is heap that is never given back.
                    prometheus_export:
                      port: 9090

                    # The cap that makes turning those back on safe. Without a routes section OBI
                    # falls back to its `heuristic` decorator, which replaces only the path segments
                    # that look like ids — anything shaped like a directory tree survives intact, so
                    # every distinct path on the node becomes its own permanent series. That is the
                    # other half of what made the Prometheus endpoint above unbounded, and it is not
                    # fixed by switching the endpoint off: it comes straight back with it.
                    # `low-cardinality` applies the same heuristic first, then caps the distinct
                    # values per path segment per service and wildcards the rest.
                    routes:
                      unmatched: low-cardinality
                      max_path_segment_cardinality: 10

                    # Override the chart's ${HOST_IP} default → the EntKube collector's OTLP gRPC
                    # receiver. The collector enriches (k8sattributes) and forwards to the native
                    # store.
                    otel_traces_export:
                      endpoint: http://otel-collector.monitoring:4317
                      protocol: grpc
                      # The OTLP exporter's own logger, which upstream leaves OFF. That default is the
                      # reason a broken export is indistinguishable from a quiet cluster: OBI keeps
                      # logging "instrumenting process" for every workload it finds while not one span
                      # leaves the node, and nothing anywhere says so. A dropped batch, a refused
                      # connection, a DNS failure reaching the collector Service, a deadline exceeded —
                      # all of it is silent, and the only symptom is an empty Traces view weeks later.
                      # `error` costs nothing when the export works and names the problem when it does
                      # not. Raise to debug only while diagnosing; upstream warns it prints gigabytes.
                      otel_sdk_log_level: error
                      # The protocols to load probes for. The default is a dozen (redis, kafka,
                      # mqtt, nats, amqp, mongo, couchbase, memcached, sunrpc...), and each one is
                      # another program plus its maps on every instrumented executable. These three
                      # cover what a web workload actually shows in the trace view; add the ones
                      # you run. NB this key belongs to the EXPORTER section — at the top level of
                      # the config it is silently ignored, which is how a cluster ends up paying
                      # for every protocol while its config appears to select one.
                      instrumentations:
                        - http
                        - grpc
                        - sql
                """
        },

        // ── EntKube telemetry (in-cluster) ──

        new CatalogEntry
        {
            Key = "entkube-telemetry-indexer",
            DisplayName = "EntKube Telemetry Indexer",
            Retired = true,
            Description = "RETIRED — do not install. Telemetry is held by the management plane again: collectors ship to EntKube's own /ingest/otlp, which indexes into segments on its disk and seals them to the object storage you assign, offloading oldest-first as the disk fills. See docs/telemetry-central-again.md. This entry remains only so an indexer already installed can be upgraded or uninstalled. Previously: indexed this cluster's logs and traces INSIDE the cluster instead of shipping them across the WAN to EntKube. Receives OTLP from the EntKube Telemetry Collector, writes a Lucene inverted index on a PersistentVolume (hot), keeps recently sealed segments on the same volume (warm), and seals them to S3-compatible object storage (cold). EntKube then makes one query request per user action instead of carrying every log line of every cluster into one process. Real full-text search on the message body plus term lookups on namespace/pod/container/severity/trace id — not Loki's label-only indexing, and with none of Elasticsearch's shard allocation or mapping management: a segment is an immutable file with a fixed schema. Single replica by design (the engine is single-writer); scale reads with the Query component.",
            Icon = "bi-hdd-stack",
            Category = "Monitoring",
            HelmRepoUrl = "oci://entit.azurecr.io/helm",
            HelmChartName = "entkube-telemetry",
            HelmChartVersion = "0.5.5",
            ImageRegistryHost = "entit.azurecr.io",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "entkube-telemetry",
            // Nothing depends on this any more. It was briefly the collector's DESTINATION, and so the
            // collector depended on it; that dependency is gone with the direction — a dependency on a
            // retired entry is an install that cannot complete. See RetiredCatalogEntryTests.
            Dependencies = [],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "pv-size", Label = "Data Volume Size",
                    YamlPath = "indexer.persistence.size", Type = FormFieldType.Text,
                    DefaultValue = "20Gi", Placeholder = "e.g. 20Gi, 100Gi",
                    HelpText = "Holds the active index plus the warm tier. Keep it comfortably above the warm-tier ceiling below, or eviction runs constantly."
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "indexer.persistence.storageClass", Type = FormFieldType.Text,
                    Placeholder = "e.g. local-path, longhorn, gp3",
                    HelpText = "Leave empty for the cluster default. Prefer SSD-backed storage — this volume is on the query path."
                },
                new ComponentFormField
                {
                    Key = "warm-retention-days", Label = "Warm tier (days on local disk)",
                    YamlPath = "telemetry.warmRetentionDays", Type = FormFieldType.Number,
                    DefaultValue = "3",
                    HelpText = "How much sealed history stays on the volume, where queries read it without touching object storage. Past this it is served cold and re-cached on demand — nothing is lost, it is just slower."
                },
                new ComponentFormField
                {
                    Key = "warm-max-bytes", Label = "Warm tier size ceiling (bytes)",
                    YamlPath = "telemetry.warmMaxBytes", Type = FormFieldType.Number,
                    DefaultValue = "4294967296",
                    HelpText = "Backstop for a burst that seals more than the day window anticipated: least-recently-used segments are evicted first. 0 disables the size bound. Default 4 GiB — keep it well under the volume size, and further under it without object storage, where the sealed archives share the same disk."
                },
                new ComponentFormField
                {
                    Key = "volume-high-water", Label = "Volume high-water mark (%)",
                    YamlPath = "telemetry.volumeHighWaterPercent", Type = FormFieldType.Number,
                    DefaultValue = "85",
                    HelpText = "Used-percentage of the volume at which the indexer starts reclaiming space. This is the bound on the DISK; every other setting here bounds one consumer of it. A full volume fails writes, and the collector upstream then buffers until it is OOM-killed — so this triggers well before that."
                },
                new ComponentFormField
                {
                    Key = "volume-target", Label = "Reclaim down to (%)",
                    YamlPath = "telemetry.volumeTargetPercent", Type = FormFieldType.Number,
                    DefaultValue = "70",
                    HelpText = "Where reclaiming stops. Below the high-water mark on purpose: reclaiming back to exactly the trigger would fire again on the next cycle, taking a little more each time."
                },
                new ComponentFormField
                {
                    Key = "drop-oldest-when-full", Label = "Drop oldest data when the volume fills",
                    YamlPath = "telemetry.dropOldestWhenFull", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "When the volume is at its high-water mark with nothing left to evict, delete the OLDEST sealed segments to keep recording. Applies only without object storage, where the archives are on this volume — with a bucket, deleting them frees nothing here. Turn it off only if you would rather the indexer stop than lose the far end of the window; it will stop, and the collector upstream will be OOM-killed with it."
                },
                new ComponentFormField
                {
                    Key = "trace-sample-rate", Label = "Raw span sampling (%)",
                    YamlPath = "telemetry.traceSampleRatePercent", Type = FormFieldType.Number,
                    DefaultValue = "100",
                    HelpText = "Keeps this fraction of ordinary traces' raw spans. Traces with any error, or any span slower than the keep threshold, are ALWAYS kept. 100 = no sampling. Lower it if eBPF tracing is producing more spans than you need waterfalls for."
                },
                new ComponentFormField
                {
                    Key = "image-pull-secret", Label = "Image Pull Secret",
                    YamlPath = "imagePullSecrets.0.name", Type = FormFieldType.Text,
                    Placeholder = "e.g. entkube-registry",
                    HelpText = "Name of an existing image-pull Secret in this namespace, if the EntKube registry is private. The CLUSTER pulls this image, not EntKube, so EntKube's own registry credentials do not apply — create the Secret in the target namespace first (kubectl create secret docker-registry). Leave blank for a public registry."
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "Segment Object Storage",
                    YamlPath = "entkube-telemetry:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for sealed log/trace segments — this cluster's telemetry lives here, and EntKube reads it from here rather than being sent a copy. Assign one at install: without a bucket the node seals to its own volume, so sealed history dies with the volume, a separate query component cannot read it at all, and the size budget below cannot be enforced (the volume guard bounds the disk instead)."
                },
                // Hidden — written by EntKubeTelemetryService and injected at install time.
                new ComponentFormField
                {
                    Key = "telemetry-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "objectStorage.accessKey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "objectStorage.secretKey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-s3-secret-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-ingest-token", Label = "Ingest Token",
                    YamlPath = "node.ingestToken", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-ingest-token", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-query-token", Label = "Query Token",
                    YamlPath = "node.queryToken", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-query-token", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "object-storage-max-bytes", Label = "Object storage size budget (bytes, 0 = unlimited)",
                    YamlPath = "telemetry.objectStorageMaxBytes", Type = FormFieldType.Number,
                    DefaultValue = "0",
                    HelpText = "Total bytes of sealed archives this cluster may hold in its bucket, across logs, spans and RUM. Retention (below) bounds telemetry in TIME, which bounds the bucket only if you already know the cluster's log rate — this bounds the bill. Past the ceiling the oldest segments are deleted, oldest-first and proportionally across signals, down to 90% of it. 0 keeps today's behaviour: age alone decides. 53687091200 is 50 GiB."
                },
                new ComponentFormField
                {
                    Key = "retention-days", Label = "Retention (days)",
                    YamlPath = "telemetry.retentionDays", Type = FormFieldType.Number,
                    DefaultValue = "90",
                    HelpText = "How long sealed segments are kept at all. WARN-and-above logs and trace summaries keep this full window."
                },
                new ComponentFormField
                {
                    Key = "verbose-retention-days", Label = "DEBUG/INFO log retention (days)",
                    YamlPath = "telemetry.verboseLogRetentionDays", Type = FormFieldType.Number,
                    DefaultValue = "14",
                    HelpText = "Most log VOLUME is low-severity noise, so it ages out early while warnings and errors keep the full window. The single biggest lever on stored size."
                },
                new ComponentFormField
                {
                    Key = "raw-span-retention-days", Label = "Raw span retention (days)",
                    YamlPath = "telemetry.rawSpanRetentionDays", Type = FormFieldType.Number,
                    DefaultValue = "30",
                    HelpText = "Deep waterfall detail, by far the largest signal. The per-trace summary index that powers the trace list keeps the full retention regardless, so you still see WHICH traces happened for the whole window."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "indexer.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "2Gi", Placeholder = "e.g. 2Gi, 4Gi",
                    HelpText = "Lucene memory-maps segments, so most of the working set is page cache rather than heap. Raise this for high ingest rates or very wide queries."
                },
            ],
        },

        new CatalogEntry
        {
            Key = "entkube-telemetry-query",
            DisplayName = "EntKube Telemetry Query",
            Retired = true,
            Description = "RETIRED — do not install; it has nothing to read from once the indexer beside it is gone. See docs/telemetry-central-again.md. This entry remains only so a querier already installed can be uninstalled. Previously: scaled out the telemetry READ path. Searches sealed segments straight from object storage and merges the indexer's not-yet-sealed events, so a heavy query never competes with ingest for the indexer's CPU. Optional: the indexer answers every query on its own, so add this only when query load warrants it or you want more read capacity than one pod. Requires the EntKube Telemetry Indexer on the same cluster — it borrows the segment list and the hot tier from it.",
            Icon = "bi-search",
            Category = "Monitoring",
            HelmRepoUrl = "oci://entit.azurecr.io/helm",
            HelmChartName = "entkube-telemetry",
            HelmChartVersion = "0.5.5",
            ImageRegistryHost = "entit.azurecr.io",
            DefaultNamespace = "monitoring",
            DefaultReleaseName = "entkube-telemetry-query",
            Dependencies = ["entkube-telemetry-indexer"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "querier-enabled", Label = "Enable query pods",
                    YamlPath = "querier.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true", Hidden = true
                },
                // Both components install the same chart, which renders the indexer by default. Without
                // this, installing the Query component stands up a SECOND indexer — one that receives
                // nothing, because the collector ships to a single endpoint, and holds an empty volume.
                new ComponentFormField
                {
                    Key = "indexer-enabled", Label = "Deploy an indexer in this release",
                    YamlPath = "indexer.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false", Hidden = true
                },
                new ComponentFormField
                {
                    // Overwritten at registration by EntKubeTelemetryService.ApplyIndexerUrlDefault with the
                    // address of the Indexer actually installed on this cluster. This literal is only the
                    // fallback, and it is derived rather than typed: the Service name is the chart's
                    // fullname for the INDEXER's release, which is the operator's to choose. Get it wrong
                    // and the querier fails EVERY query on both tiers with a DNS error while looking healthy.
                    Key = EntKubeTelemetryService.IndexerUrlFieldKey, Label = "Indexer URL",
                    YamlPath = EntKubeTelemetryService.IndexerUrlYamlPath, Type = FormFieldType.Text,
                    DefaultValue = EntKubeTelemetryService.IndexerServiceUrl("entkube-telemetry", "monitoring"),
                    Placeholder = "http://<indexer-release>-entkube-telemetry-indexer.monitoring:8080",
                    HelpText = "In-cluster address of the Indexer this component reads the hot tier and the segment list from. Pre-filled from the Indexer installed on this cluster — including its release-name prefix, which the chart puts on every object. Change it only to federate with an indexer EntKube did not install."
                },
                new ComponentFormField
                {
                    Key = "replicas", Label = "Replicas",
                    YamlPath = "querier.replicas", Type = FormFieldType.Number,
                    DefaultValue = "2",
                    HelpText = "Each replica gets its own segment cache volume, so queries spread across them without sharing disk."
                },
                new ComponentFormField
                {
                    Key = "pv-size", Label = "Cache Volume Size (per replica)",
                    YamlPath = "querier.persistence.size", Type = FormFieldType.Text,
                    DefaultValue = "20Gi", Placeholder = "e.g. 20Gi, 100Gi",
                    HelpText = "A read-through cache of cold segments. Keep it above the size ceiling below — the cache is bounded by that number, not by the volume, so a smaller volume fills before eviction starts."
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "querier.persistence.storageClass", Type = FormFieldType.Text,
                    Placeholder = "e.g. local-path, longhorn, gp3",
                    HelpText = "Leave empty for the cluster default."
                },
                new ComponentFormField
                {
                    Key = "warm-max-bytes", Label = "Cache size ceiling (bytes)",
                    YamlPath = "telemetry.warmMaxBytes", Type = FormFieldType.Number,
                    DefaultValue = "8589934592",
                    HelpText = "Bounds the downloaded-segment cache, evicting least-recently-used first. Unlike the indexer, a querier does NOT age its cache by event time — a query over old logs would otherwise download those segments and discard them immediately, re-downloading on every repeat."
                },
                new ComponentFormField
                {
                    Key = "image-pull-secret", Label = "Image Pull Secret",
                    YamlPath = "imagePullSecrets.0.name", Type = FormFieldType.Text,
                    Placeholder = "e.g. entkube-registry",
                    HelpText = "Name of an existing image-pull Secret in this namespace, if the EntKube registry is private. The CLUSTER pulls this image, not EntKube, so EntKube's own registry credentials do not apply — create the Secret in the target namespace first (kubectl create secret docker-registry). Leave blank for a public registry."
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "Segment Object Storage",
                    YamlPath = "entkube-telemetry:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for sealed log/trace segments — this cluster's telemetry lives here, and EntKube reads it from here rather than being sent a copy. Assign one at install: without a bucket the node seals to its own volume, so sealed history dies with the volume, a separate query component cannot read it at all, and the size budget below cannot be enforced (the volume guard bounds the disk instead)."
                },
                // Hidden — written by EntKubeTelemetryService and injected at install time.
                new ComponentFormField
                {
                    Key = "telemetry-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "objectStorage.accessKey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "objectStorage.secretKey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-s3-secret-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-ingest-token", Label = "Ingest Token",
                    YamlPath = "node.ingestToken", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-ingest-token", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "telemetry-query-token", Label = "Query Token",
                    YamlPath = "node.queryToken", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "telemetry-query-token", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "retention-days", Label = "Retention (days)",
                    YamlPath = "telemetry.retentionDays", Type = FormFieldType.Number,
                    DefaultValue = "90",
                    HelpText = "How long sealed segments are kept at all. WARN-and-above logs and trace summaries keep this full window."
                },
                new ComponentFormField
                {
                    Key = "verbose-retention-days", Label = "DEBUG/INFO log retention (days)",
                    YamlPath = "telemetry.verboseLogRetentionDays", Type = FormFieldType.Number,
                    DefaultValue = "14",
                    HelpText = "Most log VOLUME is low-severity noise, so it ages out early while warnings and errors keep the full window. The single biggest lever on stored size."
                },
                new ComponentFormField
                {
                    Key = "raw-span-retention-days", Label = "Raw span retention (days)",
                    YamlPath = "telemetry.rawSpanRetentionDays", Type = FormFieldType.Number,
                    DefaultValue = "30",
                    HelpText = "Deep waterfall detail, by far the largest signal. The per-trace summary index that powers the trace list keeps the full retention regardless, so you still see WHICH traces happened for the whole window."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "querier.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "2Gi", Placeholder = "e.g. 2Gi, 4Gi",
                    HelpText = "Raise for wide queries over long windows, which materialize more rows."
                },
            ],
        },

        // ── Storage ──

        new CatalogEntry
        {
            Key = "velero",
            DisplayName = "Velero",
            Description = "Cluster backup and disaster recovery. Backs up Kubernetes resources and "
                        + "persistent volume data to S3-compatible object storage, on a schedule, "
                        + "and restores them into this or another cluster.",
            Icon = "bi-shield-check",
            Category = "Storage",
            HelmRepoUrl = "https://vmware-tanzu.github.io/helm-charts",
            HelmChartName = "velero",
            HelmChartVersion = "12.1.0",
            DefaultNamespace = "velero",
            DefaultReleaseName = "velero",
            // Velero's own CRDs. Their presence is what the component scan uses to notice an
            // installation that was made with the velero CLI rather than through EntKube.
            DetectionCrds = ["backups.velero.io", "schedules.velero.io", "restores.velero.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "storage-link", Label = "Backup Storage",
                    YamlPath = "velero:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket that will hold the backups, chosen from this tenant's "
                             + "registered storage. Endpoint, region, bucket and credentials all come from "
                             + "the storage link — nothing is retyped here, so a rotated key is picked up by "
                             + "re-applying rather than by editing Helm values."
                },
                new ComponentFormField
                {
                    Key = "deploy-node-agent", Label = "Back up volume data",
                    YamlPath = "deployNodeAgent", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Runs the node agent so backups capture persistent volume CONTENTS, not just "
                             + "the PVC objects. With this off a restore returns empty volumes, which looks "
                             + "like success until someone opens the application."
                },
                // Velero reads its cloud credentials from a single INI file rather than from
                // separate values, so this is one secret holding the whole block. Written by
                // VeleroService from the selected storage link; never entered by hand.
                new ComponentFormField
                {
                    Key = "velero-s3-credentials", Label = "S3 Credentials",
                    YamlPath = "credentials.secretContents.cloud", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "velero-s3-credentials", Hidden = true
                },
            ],
            DefaultValues = """
                # Velero needs a provider plugin; the AWS plugin also serves every
                # S3-compatible store (MinIO, Cleura, Ceph RGW), so it is the right
                # default even when the backend is not AWS.
                initContainers:
                  - name: velero-plugin-for-aws
                    image: velero/velero-plugin-for-aws:v1.13.1
                    volumeMounts:
                      - mountPath: /target
                        name: plugins

                configuration:
                  backupStorageLocation:
                    - name: default
                      provider: aws
                      default: true
                      # bucket, region and s3Url are written from the selected storage link.
                      bucket: ""
                      config:
                        region: us-east-1
                        s3Url: ""
                        # Path-style addressing: MinIO and most S3-compatible stores do not
                        # serve virtual-hosted-style bucket URLs.
                        s3ForcePathStyle: "true"

                  # Back every volume up through the node agent, without needing a
                  # backup.velero.io/backup-volumes annotation on each pod.
                  #
                  # This is REQUIRED alongside snapshotsEnabled: false. With snapshots off
                  # there is no VolumeSnapshotLocation, so if file-system backup is also off
                  # (the chart's default) a volume can be backed up by neither route —
                  # Velero errors on every PVC and the backup ends PartiallyFailed with
                  # nothing restorable.
                  defaultVolumesToFsBackup: true

                # File-system backup captures volume DATA, not just the PVC objects. Without
                # it a restore brings back empty volumes, which looks like success right up
                # until someone opens the application.
                deployNodeAgent: true

                # No VolumeSnapshotLocation: this configuration backs volumes up through the
                # node agent to the same S3 bucket, rather than through cloud disk snapshots.
                snapshotsEnabled: false

                credentials:
                  useSecret: true

                resources:
                  requests:
                    cpu: 200m
                    memory: 256Mi
                  limits:
                    memory: 1Gi
                """,
        },

        new CatalogEntry
        {
            Key = "seaweedfs",
            DisplayName = "SeaweedFS",
            Description = "S3-compatible object storage (Apache-2.0) for application data, backups and artifacts. Runs a master, a volume server, a filer and an S3 gateway; with the default release name the gateway is seaweedfs-s3.<namespace>:8333 and its admin keys are in the seaweedfs-s3-secret Secret, which the chart keeps on uninstall. NetworkPolicies admit only the S3 port from outside the release (and, where EntKube runs Prometheus on the cluster, Prometheus to the metrics port); the master, filer and volume servers (HTTP and gRPC) are reachable only by the release's own pods, which needs a CNI that enforces NetworkPolicy. One per cluster under the default release name, because the chart's ClusterRole name is not per namespace. Replaces MinIO, whose server image is no longer published.",
            Icon = "bi-bucket",
            Category = "Storage",
            HelmRepoUrl = "https://seaweedfs.github.io/seaweedfs/helm",
            HelmChartName = "seaweedfs",
            HelmChartVersion = "4.54.0",
            DefaultNamespace = "seaweedfs",
            DefaultReleaseName = "seaweedfs",
            FormFields =
            [
                // The only size offered in the form. The chart's resize hook grows the volume
                // server's existing PVCs on upgrade; the filer's and master's volumeClaimTemplates
                // have no such hook and are immutable once installed, so they stay in the values.
                // The number of volume servers is not offered either: the chart requires one node
                // per server, and with no replication configured, removing a server strands the
                // objects stored on it.
                new ComponentFormField
                {
                    Key = "volume-size", Label = "Volume Server Storage",
                    YamlPath = "volume.dataDirs.0.size", Type = FormFieldType.Text,
                    DefaultValue = "50Gi", Placeholder = "e.g. 50Gi, 500Gi",
                    HelpText = "Persistent volume for object data. Every bucket takes at least one 1 GB volume, so 50Gi holds about 50 buckets. It can be raised later if the StorageClass allows volume expansion; lowering it does not shrink an existing volume."
                }
            ],
            DefaultValues = """
                # SeaweedFS: one master, one volume server, one filer and one S3 gateway.
                #
                # Every data and log directory is set explicitly. The chart's own default for
                # each is hostPath on the node, so a pod rescheduled to another node would come
                # up empty and two releases could share a directory.

                # s3.enableAuth guards only the S3 gateway. Every other server is wide open to any
                # pod that can reach it: the master's HTTP API deletes a whole bucket with
                # /col/delete and hands out volume tokens from /dir/lookup, and the filer's and
                # volume servers' gRPC ports read and delete objects with no authentication at all.
                # So the release's NetworkPolicies admit the S3 port (8333) from anywhere and
                # everything else only from the release's own pods. On a CNI that does not enforce
                # NetworkPolicy (flannel, for one) this protection is absent.
                #
                # Prometheus has to reach the metrics port (each server's metricsPort, 9327 unless
                # set). Where EntKube runs one on this cluster, each apply adds that rule for its
                # pods alone; do not open the port to everyone, because Go's pprof is served on it
                # without a password.
                networkPolicy:
                  enabled: true
                  extraIngress:
                    - ports:
                        - protocol: TCP
                          port: 8333

                # Defence in depth inside the release: the filer's and volume servers' HTTP APIs
                # refuse requests without a token signed with keys only the SeaweedFS servers hold
                # (generated into the <release>-security-config ConfigMap, kept on upgrade). This
                # does not cover the master or any gRPC port, which is why the policy above exists.
                global:
                  seaweedfs:
                    securityConfig:
                      jwtSigning:
                        volumeWrite: true
                        volumeRead: true
                        filerWrite: true
                        filerRead: true

                master:
                  replicas: 1
                  defaultReplication: "000"
                  # Every bucket is its own collection, and the first write to a collection
                  # creates this many volumes (1 GB slots by default). The chart's 7 fills the
                  # slots a 50Gi volume server has after about seven buckets.
                  extraEnvironmentVars:
                    WEED_MASTER_VOLUME_GROWTH_COPY_1: "1"
                  data:
                    type: persistentVolumeClaim
                    size: 2Gi
                    storageClass: ""
                  logs:
                    type: emptyDir
                  resources:
                    requests: {cpu: 50m, memory: 64Mi}
                    limits: {memory: 512Mi}
                  podSecurityContext:
                    enabled: true
                    runAsNonRoot: true
                    # The image declares no USER, so it would run as root without these.
                    runAsUser: 1000
                    runAsGroup: 1000
                    fsGroup: 1000
                    seccompProfile: {type: RuntimeDefault}
                  containerSecurityContext:
                    enabled: true
                    allowPrivilegeEscalation: false
                    readOnlyRootFilesystem: true
                    capabilities: {drop: ["ALL"]}

                volume:
                  replicas: 1
                  dataDirs:
                    - name: data
                      type: persistentVolumeClaim
                      size: 50Gi
                      storageClass: ""
                      maxVolumes: 0
                  logs:
                    type: emptyDir
                  resources:
                    requests: {cpu: 100m, memory: 128Mi}
                    limits: {memory: 1Gi}
                  podSecurityContext:
                    enabled: true
                    runAsNonRoot: true
                    runAsUser: 1000
                    runAsGroup: 1000
                    fsGroup: 1000
                    seccompProfile: {type: RuntimeDefault}
                  containerSecurityContext:
                    enabled: true
                    allowPrivilegeEscalation: false
                    readOnlyRootFilesystem: true
                    capabilities: {drop: ["ALL"]}

                filer:
                  replicas: 1
                  defaultReplicaPlacement: "000"
                  data:
                    type: persistentVolumeClaim
                    size: 5Gi
                    storageClass: ""
                  logs:
                    type: emptyDir
                  resources:
                    requests: {cpu: 50m, memory: 128Mi}
                    limits: {memory: 1Gi}
                  podSecurityContext:
                    enabled: true
                    runAsNonRoot: true
                    runAsUser: 1000
                    runAsGroup: 1000
                    fsGroup: 1000
                    seccompProfile: {type: RuntimeDefault}
                  containerSecurityContext:
                    enabled: true
                    allowPrivilegeEscalation: false
                    readOnlyRootFilesystem: true
                    capabilities: {drop: ["ALL"]}

                s3:
                  enabled: true
                  # Without auth the gateway accepts anonymous requests.
                  enableAuth: true
                  replicas: 1
                  logs:
                    type: emptyDir
                  resources:
                    requests: {cpu: 50m, memory: 64Mi}
                    limits: {memory: 512Mi}
                  podSecurityContext:
                    enabled: true
                    runAsNonRoot: true
                    runAsUser: 1000
                    runAsGroup: 1000
                    fsGroup: 1000
                    seccompProfile: {type: RuntimeDefault}
                  containerSecurityContext:
                    enabled: true
                    allowPrivilegeEscalation: false
                    readOnlyRootFilesystem: true
                    capabilities: {drop: ["ALL"]}
                """
        },

        new CatalogEntry
        {
            Key = "minio",
            DisplayName = "MinIO",
            Retired = true,
            Description = "RETIRED — do not install; use SeaweedFS. MinIO no longer publishes its server image: as of 2026-11-20 quay.io/minio/minio answers \"no such manifest\" for the tag this chart pins and docker.io/minio/minio no longer exists, so a fresh install cannot start a pod. This entry remains only so a MinIO already installed can be upgraded or uninstalled. Previously: S3-compatible object storage for application data, backups and artifacts.",
            Icon = "bi-bucket",
            Category = "Storage",
            HelmRepoUrl = "https://charts.min.io/",
            HelmChartName = "minio",
            DefaultNamespace = "minio",
            DefaultReleaseName = "minio",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "root-user", Label = "Root User",
                    YamlPath = "rootUser", Type = FormFieldType.Text,
                    DefaultValue = "admin",
                    HelpText = "Admin username for the MinIO console"
                },
                new ComponentFormField
                {
                    Key = "root-password", Label = "Root Password",
                    YamlPath = "rootPassword", Type = FormFieldType.Password,
                    DefaultValue = "changeme123",
                    HelpText = "Admin password — change this before production use"
                },
                new ComponentFormField
                {
                    Key = "mode", Label = "Deployment Mode",
                    YamlPath = "mode", Type = FormFieldType.Select,
                    DefaultValue = "standalone",
                    Options = ["standalone", "distributed"],
                    HelpText = "Standalone for dev/small, distributed for HA"
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "persistence.size", Type = FormFieldType.Text,
                    DefaultValue = "50Gi", Placeholder = "e.g. 50Gi, 100Gi, 500Gi",
                    HelpText = "Persistent volume size for object storage"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "250m", Placeholder = "e.g. 250m, 500m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi"
                }
            ],
            DefaultValues = """
                # MinIO root credentials
                rootUser: admin
                rootPassword: changeme123
                
                # Storage configuration
                mode: standalone
                persistence:
                  enabled: true
                  size: 50Gi

                # Resource allocation
                resources:
                  requests:
                    memory: 512Mi
                    cpu: 250m

                # Container hardening. MinIO already runs as non-root uid 1000 with
                # fsGroup 1000 (pod-level securityContext, left untouched). readOnly
                # rootfs is kept off — MinIO writes to local paths.
                containerSecurityContext:
                  runAsNonRoot: true
                  allowPrivilegeEscalation: false
                  capabilities:
                    drop: ["ALL"]
                  seccompProfile:
                    type: RuntimeDefault
                  readOnlyRootFilesystem: false
                """
        },

        new CatalogEntry
        {
            Key = "minio-operator",
            DisplayName = "MinIO Operator",
            Retired = true,
            Description = "RETIRED — do not install; use SeaweedFS. The operator's own image still pulls, but every Tenant it runs needs the MinIO server image, which is no longer published (see the MinIO entry). This entry remains only so an operator already installed can be upgraded or uninstalled. Previously: managed MinIO Tenant instances through the minio.min.io/v2 Tenant CRD.",
            Icon = "bi-bucket-fill",
            Category = "Storage",
            HelmRepoUrl = "https://operator.min.io/",
            HelmChartName = "operator",
            DefaultNamespace = "minio-operator",
            DefaultReleaseName = "minio-operator",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "operator.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "200m", Placeholder = "e.g. 200m, 500m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "operator.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                }
            ],
            DefaultValues = """
                operator:
                  resources:
                    requests:
                      memory: 256Mi
                      cpu: 200m
                """
        },

        new CatalogEntry
        {
            Key = "snapshot-controller",
            DisplayName = "CSI Snapshot Controller",
            Description = "Installs the VolumeSnapshot, VolumeSnapshotClass and VolumeSnapshotContent CRDs and the controller that acts on them, so a CSI driver can snapshot PersistentVolumes. KubeVirt VM snapshots and Velero's CSI snapshot backups both need it. Managed clusters (EKS, GKE, AKS) usually ship one already. Snapshots also need a CSI driver that supports them and a VolumeSnapshotClass for that driver.",
            Icon = "bi-camera",
            Category = "Storage",
            // kubernetes-csi publishes external-snapshotter as raw manifests only; this is the
            // community chart packaging the same upstream controller image and CRDs.
            HelmRepoUrl = "https://piraeus.io/helm-charts/",
            HelmChartName = "snapshot-controller",
            HelmChartVersion = "5.4.0",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "snapshot-controller",
            // These CRDs belong to this component and to nothing else in the catalog. A CSI driver
            // that merely USES them (Cinder) must not detect by them, or every cluster with snapshots
            // reports that driver as installed. NoTwoEntriesDetectByTheSameCrd holds that line.
            DetectionCrds = ["volumesnapshotclasses.snapshot.storage.k8s.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-crds", Label = "Install CRDs",
                    YamlPath = "installCRDs", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Turn off when the snapshot CRDs already exist on the cluster but no controller runs: Helm will not take over CRDs it did not create, and the install fails on them."
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "controller.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "64Mi", Placeholder = "e.g. 64Mi, 128Mi"
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "controller.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                }
            ],
            DefaultValues = """
                installCRDs: true

                # Keep the CRDs when this release is uninstalled. Deleting a CRD deletes every object
                # of that kind, so the chart's default (false) would take every VolumeSnapshot on the
                # cluster with it, and with them the snapshots of a Delete-policy class.
                keepCRDs: true

                controller:
                  replicaCount: 1
                  resources:
                    requests:
                      cpu: 10m
                      memory: 64Mi
                    limits:
                      memory: 256Mi
                """
        },

        // ── Databases ──

        new CatalogEntry
        {
            Key = "cloudnative-pg",
            DisplayName = "CloudNativePG",
            Description = "Kubernetes operator for managing PostgreSQL clusters. Handles provisioning, high availability, backups, and automated failover.",
            Icon = "bi-database",
            Category = "Databases",
            HelmRepoUrl = "https://cloudnative-pg.github.io/charts",
            HelmChartName = "cloudnative-pg",
            DefaultNamespace = "cnpg-system",
            DefaultReleaseName = "cnpg",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "barman-cloud-plugin", Label = "Install Barman Cloud Plugin",
                    YamlPath = "subchart:plugin-barman-cloud", Type = FormFieldType.Toggle,
                    DefaultValue = "true"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                }
            ],
            DefaultValues = """
                # Operator configuration
                resources:
                  requests:
                    memory: 256Mi
                    cpu: 100m
                """
        },

        new CatalogEntry
        {
            Key = "mongodb-community-operator",
            DisplayName = "MongoDB Community Operator",
            Description = "Official MongoDB Kubernetes operator for deploying and managing MongoDB replica sets. Handles provisioning, scaling, upgrades, and user management. Backups are managed independently via S3-backed Jobs.",
            Icon = "bi-database-gear",
            Category = "Databases",
            HelmRepoUrl = "https://mongodb.github.io/helm-charts",
            HelmChartName = "community-operator",
            DefaultNamespace = "mongodb-system",
            DefaultReleaseName = "mongodb-operator",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "watch-namespace", Label = "Watch Namespace",
                    YamlPath = "operator.watchNamespace", Type = FormFieldType.Text,
                    DefaultValue = "*", Placeholder = "* for all, or specific namespace",
                    HelpText = "Which namespaces the operator watches for MongoDBCommunity resources"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "operator.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "operator.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                }
            ],
            DefaultValues = """
                # MongoDB Community Operator configuration
                operator:
                  watchNamespace: "*"
                  resources:
                    requests:
                      memory: 256Mi
                      cpu: 100m
                  # Container hardening for the operator pod (chart's operator.securityContext
                  # default is empty). Pod-level already defaults to runAsNonRoot/uid 2000.
                  # The managed mongod pods are handled separately in MongoService.
                  securityContext:
                    runAsNonRoot: true
                    allowPrivilegeEscalation: false
                    capabilities:
                      drop: ["ALL"]
                    seccompProfile:
                      type: RuntimeDefault
                """
        },

        // ── Identity ──

        new CatalogEntry
        {
            Key = "keycloak",
            DisplayName = "Keycloak",
            Description = "Open-source identity and access management. Provides SSO, user federation, social login, and fine-grained authorization. Can be exposed externally via Gateway API.",
            Icon = "bi-shield-lock",
            Category = "Identity",
            HelmRepoUrl = "https://codecentric.github.io/helm-charts",
            HelmChartName = "keycloakx",
            DefaultNamespace = "keycloak",
            DefaultReleaseName = "keycloak",
            // Slow startup: DB schema init/migration before the server reports Ready.
            InstallTimeout = "30m0s",
            RequiresOneOf =
            [
                new DependencyRequirement
                {
                    Label = "Ingress Controller",
                    Options = ["traefik", "istio"]
                }
            ],
            Dependencies = ["cert-manager", "letsencrypt-issuer", "cloudnative-pg"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "cnpg-database", Label = "Database",
                    YamlPath = "cnpg:database-id", Type = FormFieldType.CnpgDatabase,
                    HelpText = "Managed PostgreSQL database for Keycloak (credentials synced to K8s Secret)"
                },
                new ComponentFormField
                {
                    Key = "admin-url", Label = "Admin URL",
                    YamlPath = "cnpg:admin-url", Type = FormFieldType.Text,
                    Placeholder = "https://keycloak.example.com/auth",
                    HelpText = "Public URL of the Keycloak admin console"
                },
                new ComponentFormField
                {
                    Key = "admin-username", Label = "Admin Username",
                    YamlPath = "cnpg:admin-username", Type = FormFieldType.Text,
                    DefaultValue = "admin"
                },
                new ComponentFormField
                {
                    Key = "admin-password", Label = "Admin Password",
                    YamlPath = "cnpg:admin-password", Type = FormFieldType.Password,
                    Placeholder = "Strong password for the Keycloak admin account",
                    HelpText = "Stored in vault and synced to Kubernetes Secret"
                },
                new ComponentFormField
                {
                    Key = "hostname", Label = "Public Hostname",
                    YamlPath = "cnpg:hostname", Type = FormFieldType.Text,
                    Placeholder = "keycloak.example.com",
                    HelpText = "Creates an HTTPRoute and Certificate to publish Keycloak"
                },
                new ComponentFormField
                {
                    Key = "tls-mode", Label = "TLS Mode",
                    YamlPath = "cnpg:tls-mode", Type = FormFieldType.Select,
                    DefaultValue = "ClusterIssuer",
                    Options = ["ClusterIssuer", "Manual"]
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "cnpg:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    HelpText = "cert-manager ClusterIssuer to request the TLS certificate",
                    DependsOnKey = "tls-mode", DependsOnValue = "ClusterIssuer"
                },
                new ComponentFormField
                {
                    Key = "tls-cert", Label = "TLS Certificate (PEM)",
                    YamlPath = "cnpg:tls-cert", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN CERTIFICATE-----",
                    HelpText = "Full certificate chain in PEM format",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "tls-key", Label = "TLS Private Key (PEM)",
                    YamlPath = "cnpg:tls-key", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN PRIVATE KEY-----",
                    HelpText = "Private key in PEM format",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "http-path", Label = "HTTP Relative Path",
                    YamlPath = "http.relativePath", Type = FormFieldType.Text,
                    DefaultValue = "/auth",
                    HelpText = "Base path where Keycloak is served"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "250m", Placeholder = "e.g. 250m, 500m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi"
                }
            ],
            DefaultValues = """
                # Database vendor — credentials (KC_DB_URL/USERNAME/PASSWORD) are injected via the
                # K8s Secret below, not set here directly.
                database:
                  vendor: postgres

                # All env vars (KC_BOOTSTRAP_ADMIN_USERNAME, KC_BOOTSTRAP_ADMIN_PASSWORD,
                # KC_DB_URL, KC_DB_USERNAME, KC_DB_PASSWORD) are written to this secret by
                # EntKube and read here at startup.  The name must match {releaseName}-credentials.
                extraEnvFrom: |
                  - secretRef:
                      name: keycloak-credentials

                # Disable the chart's legacy proxy setting — it injects KC_PROXY which was
                # removed in Keycloak 26 and causes kc.sh to exit with the help text.
                proxy:
                  enabled: false

                # Keycloak 26+ proxy configuration replaces KC_PROXY=edge.
                # KC_HTTP_ENABLED is set by the chart via http.relativePath — omit here to avoid duplicates.
                extraEnv: |
                  - name: KC_PROXY_HEADERS
                    value: xforwarded
                  - name: KC_HOSTNAME_STRICT
                    value: "false"

                # Explicit start args — overrides the chart's default which may include
                # --hostname-strict=false (removed in Keycloak 26, causes help-text crash).
                args:
                  - start

                # Keycloak serves Prometheus metrics and health probes on its management
                # interface (port 9000, named http-internal by the chart). The chart's
                # serviceMonitor is deliberately not turned on: it fails the install on a cluster
                # without the Prometheus Operator, and where EntKube's own kube-prometheus-stack
                # serves the cluster EntKube makes the monitor itself. Where some other Prometheus
                # should scrape Keycloak, turn the chart's on yourself. A bare enabled: true is
                # turned off at apply only where the cluster has no ServiceMonitor kind, or where
                # EntKube's own monitor for this Keycloak already runs; give the block a setting of
                # your own (an interval, say) beside it and EntKube leaves it alone everywhere.
                metrics:
                  enabled: true
                health:
                  enabled: true

                # HTTP configuration
                http:
                  relativePath: /auth

                # Resource allocation
                resources:
                  requests:
                    memory: 512Mi
                    cpu: 250m
                """
        },

        new CatalogEntry
        {
            Key = "openldap",
            DisplayName = "OpenLDAP",
            ConfiguredIn = new ServicesSection("ldap", "Services › Directory (LDAP)", RequiresApply: true),
            Description = "Managed LDAP directory (openldap-stack-ha). Provides a central directory of users, groups and service accounts over LDAP/LDAPS with optional multi-master replication. The directory (OUs, users, groups) is authored in EntKube's Directory (LDAP) tab and seeded declaratively via the chart's customLdifFiles.",
            Icon = "bi-person-vcard",
            Category = "Identity",
            HelmRepoUrl = "https://jp-gouin.github.io/helm-openldap/",
            HelmChartName = "openldap-stack-ha",
            HelmChartVersion = "4.3.3",
            DefaultNamespace = "openldap",
            DefaultReleaseName = "openldap",
            // slapd + optional replication rollout node-by-node can exceed the default 10m.
            InstallTimeout = "20m0s",
            // cert-manager is required only when TLS mode is ClusterIssuer (a real cert is
            // issued into the openldap-tls Secret before install).
            ConditionalDependencies = [new ConditionalDependency("cert-manager", "tls-mode", "ClusterIssuer")],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "base-dn", Label = "Base DN",
                    YamlPath = "ldap:base-dn", Type = FormFieldType.Text,
                    DefaultValue = "dc=example,dc=com",
                    HelpText = "Root distinguished name of the directory (derives the LDAP domain)."
                },
                new ComponentFormField
                {
                    Key = "organization", Label = "Organization",
                    YamlPath = "ldap:organization", Type = FormFieldType.Text,
                    DefaultValue = "EntKube"
                },
                new ComponentFormField
                {
                    Key = "admin-password", Label = "Admin Password",
                    YamlPath = "ldap:admin-password", Type = FormFieldType.Password,
                    Placeholder = "Password for cn=admin,<base dn>",
                    HelpText = "Stored in vault and synced to a Kubernetes Secret the chart consumes."
                },
                new ComponentFormField
                {
                    Key = "config-password", Label = "Config Admin Password",
                    YamlPath = "ldap:config-password", Type = FormFieldType.Password,
                    Placeholder = "Password for the cn=config backend",
                    HelpText = "Protects the runtime configuration (cn=config) backend."
                },
                new ComponentFormField
                {
                    Key = "tls-mode", Label = "TLS Mode",
                    YamlPath = "ldap:tls-mode", Type = FormFieldType.Select,
                    DefaultValue = "SelfSigned",
                    Options = ["SelfSigned", "ClusterIssuer", "Manual", "Off"],
                    HelpText = "Self-signed works with no dependencies (default). ClusterIssuer issues a real cert via cert-manager (needs cert-manager + a ready CA issuer)."
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "ldap:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DependsOnKey = "tls-mode", DependsOnValue = "ClusterIssuer",
                    HelpText = "Use a CA / self-signed ClusterIssuer — public ACME (Let's Encrypt) cannot issue certs for cluster-internal LDAP service names."
                },
                new ComponentFormField
                {
                    Key = "replica-count", Label = "Replicas",
                    YamlPath = "ldap:replica-count", Type = FormFieldType.Number,
                    DefaultValue = "1",
                    HelpText = "≥2 enables multi-master replication for high availability."
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "ldap:storage-size", Type = FormFieldType.Text,
                    DefaultValue = "8Gi", Placeholder = "e.g. 8Gi, 20Gi"
                },
                new ComponentFormField
                {
                    Key = "phpldapadmin-enabled", Label = "phpLDAPadmin (admin web UI)",
                    YamlPath = "ldap:phpldapadmin", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Deploy the phpLDAPadmin directory admin UI (needs an ingress controller)."
                },
                new ComponentFormField
                {
                    Key = "phpldapadmin-hostname", Label = "phpLDAPadmin Hostname",
                    YamlPath = "ldap:phpldapadmin-host", Type = FormFieldType.Text,
                    Placeholder = "ldapadmin.example.com",
                    HelpText = "Required when phpLDAPadmin is enabled.",
                    DependsOnKey = "phpldapadmin-enabled", DependsOnValue = "true"
                }
                // The LTB self-service password portal is configured from the Directory (LDAP) tab only:
                // its upstream chart image was removed from public registries, so it requires an explicit
                // image override (settable in that tab) to deploy.
            ],
            DefaultValues = """
                # Initial values — replaced by EntKube once the directory is configured
                # in the Directory (LDAP) tab (base DN, TLS, replication, seed entries).
                replicaCount: 1
                global:
                  ldapDomain: "dc=example,dc=com"
                phpldapadmin:
                  enabled: false
                ltb-passwd:
                  enabled: false
                persistence:
                  enabled: true
                  size: 8Gi
                """
        },

        // ── Mail ──

        new CatalogEntry
        {
            Key = "stalwart",
            DisplayName = "Stalwart Mail Server",
            ConfiguredIn = new ServicesSection("mail", "Services › Mail", RequiresApply: true),
            Description = "All-in-one mail server: SMTP, IMAP, JMAP, POP3, ManageSieve, CalDAV and CardDAV in one process. "
                + "Installing only starts the pod: domains, mailboxes, the directory and the administrator are authored "
                + "in Services › Mail and written to the server by Apply configuration there. Runs as a single replica "
                + "unless High Availability is turned on below — the embedded RocksDB store is single-writer, so scaling "
                + "out needs the shared PostgreSQL datastore, S3 blob store and Redis coordinator that setting asks for. "
                + "Authenticates against the cluster's OpenLDAP directory, or against Keycloak over OIDC so webmail can sign in with single sign-on. The mail ports get their own LoadBalancer address (mail needs matching forward and reverse DNS); the admin UI and JMAP are published through the cluster's gateway. Domains, mailboxes, listeners and the rspamd hook are authored in EntKube's Mail tab and applied declaratively.",
            Icon = "bi-envelope-at",
            Category = "Mail",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "stalwart",
            DefaultReleaseName = "stalwart",
            // cert-manager only when it is the one issuing the mail certificate. In ACME mode
            // Stalwart obtains it itself, and a manual certificate needs nothing installed.
            ConditionalDependencies = [new ConditionalDependency("cert-manager", "tls-mode", "ClusterIssuer")],
            // Deliberately no ingress requirement. The mail ports reach the world through their own
            // LoadBalancer, and the web surfaces are optional — a server with no web hostname is a
            // perfectly good internal relay. The webmail components do require a gateway, because a
            // webmail nobody can reach is not one.
            FormFields =
            [
                new ComponentFormField
                {
                    // Deliberately not keyed "hostname": that key is treated across the Components
                    // tab as "the hostname of this component's external route", and the route here
                    // belongs to admin-hostname. Sharing the key made the form re-open showing the
                    // admin hostname as the mail hostname, and saving it renamed the mail server.
                    Key = "mail-hostname", Label = "Mail Hostname",
                    YamlPath = "stalwart:mail-hostname", Type = FormFieldType.Text,
                    Placeholder = "mail.example.com",
                    HelpText = "The server's own name: its SMTP greeting, the name on its certificate, and what every MX record points at. It needs an A record on the mail LoadBalancer's address and a matching PTR, or a lot of receivers will refuse the mail."
                },
                new ComponentFormField
                {
                    Key = "admin-hostname", Label = "Web Hostname",
                    YamlPath = "stalwart:admin-hostname", Type = FormFieldType.Text,
                    Placeholder = "mailadmin.example.com",
                    HelpText = "Publishes the admin UI, JMAP and the OAuth endpoints through the cluster gateway. Leave blank to keep them reachable only inside the cluster \u2014 client auto-configuration and MTA-STS do not depend on this, they are served by the mail server on its own address."
                },
                new ComponentFormField
                {
                    Key = "admin-username", Label = "Administrator",
                    YamlPath = "stalwart:admin-username", Type = FormFieldType.Text,
                    DefaultValue = "admin"
                },
                new ComponentFormField
                {
                    Key = "admin-password", Label = "Administrator Password",
                    YamlPath = "stalwart:admin-password", Type = FormFieldType.Password,
                    HelpText = "Stored in the vault. EntKube uses it as the recovery administrator when applying configuration, which is the only credential that works before a directory exists."
                },
                new ComponentFormField
                {
                    Key = "auth-mode", Label = "Authentication",
                    YamlPath = "stalwart:auth-mode", Type = FormFieldType.Select,
                    DefaultValue = "Ldap",
                    Options = ["Ldap", "Oidc", "Internal"],
                    HelpText = "LDAP: every mail client works and mailboxes follow the directory. OIDC: Keycloak tokens, so webmail gets single sign-on — but mailboxes must be provisioned in advance and clients without OAUTHBEARER need app passwords. Stalwart accepts one directory at a time."
                },
                new ComponentFormField
                {
                    Key = "ldap-url", Label = "LDAP URL",
                    YamlPath = "stalwart:ldap-url", Type = FormFieldType.Text,
                    Placeholder = "ldap://openldap.openldap.svc.cluster.local:389",
                    DependsOnKey = "auth-mode", DependsOnValue = "Ldap",
                    HelpText = "Leave blank and link an EntKube-managed OpenLDAP directory in the Mail tab instead — the URL, base DN and bind DN are then derived from it."
                },
                new ComponentFormField
                {
                    Key = "ldap-base-dn", Label = "LDAP Base DN",
                    YamlPath = "stalwart:ldap-base-dn", Type = FormFieldType.Text,
                    Placeholder = "dc=example,dc=com",
                    DependsOnKey = "auth-mode", DependsOnValue = "Ldap"
                },
                new ComponentFormField
                {
                    Key = "ldap-bind-dn", Label = "LDAP Bind DN",
                    YamlPath = "stalwart:ldap-bind-dn", Type = FormFieldType.Text,
                    Placeholder = "cn=admin,dc=example,dc=com",
                    DependsOnKey = "auth-mode", DependsOnValue = "Ldap"
                },
                new ComponentFormField
                {
                    Key = "ldap-bind-password", Label = "LDAP Bind Password",
                    YamlPath = "stalwart:ldap-bind-password", Type = FormFieldType.Password,
                    DependsOnKey = "auth-mode", DependsOnValue = "Ldap",
                    HelpText = "Stored in the vault and reaches the server as an environment variable, so it never appears in the applied configuration."
                },
                new ComponentFormField
                {
                    Key = "oidc-realm", Label = "Keycloak Realm",
                    YamlPath = "stalwart:oidc-realm", Type = FormFieldType.KeycloakRealmSelector,
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc",
                    HelpText = "Pick a realm on this cluster's Keycloak and the issuer URL below is filled in from it. Stalwart validates tokens rather than issuing them, so it needs no client of its own — the webmail's client is the one that gets registered."
                },
                new ComponentFormField
                {
                    Key = "oidc-issuer", Label = "Keycloak Realm URL",
                    YamlPath = "stalwart:oidc-issuer", Type = FormFieldType.Text,
                    Placeholder = "https://login.example.com/auth/realms/mail",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc",
                    HelpText = "Stalwart validates access tokens against this issuer's discovery document. Filled in from the realm above when one is selected."
                },
                new ComponentFormField
                {
                    Key = "oidc-username-domain", Label = "Username Domain",
                    YamlPath = "stalwart:oidc-username-domain", Type = FormFieldType.Text,
                    Placeholder = "example.com",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc",
                    HelpText = "Appended when the username claim carries no @. Account names are full email addresses, so a realm with bare usernames needs this or no login resolves."
                },
                new ComponentFormField
                {
                    Key = "tls-mode", Label = "Mail TLS",
                    YamlPath = "stalwart:tls-mode", Type = FormFieldType.Select,
                    DefaultValue = "ClusterIssuer",
                    Options = ["ClusterIssuer", "Acme", "Manual"],
                    HelpText = "ClusterIssuer reuses the cluster's cert-manager issuer, including its DNS-01 solver, so the mail address never has to serve a challenge. Acme lets Stalwart obtain the certificate itself, which needs the mail LoadBalancer reachable on 443 or 80."
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "stalwart:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    DependsOnKey = "tls-mode", DependsOnValue = "ClusterIssuer"
                },
                new ComponentFormField
                {
                    Key = "acme-contact", Label = "ACME Contact",
                    YamlPath = "stalwart:acme-contact", Type = FormFieldType.Text,
                    Placeholder = "hostmaster@example.com",
                    DependsOnKey = "tls-mode", DependsOnValue = "Acme"
                },
                new ComponentFormField
                {
                    Key = "tls-cert", Label = "TLS Certificate (PEM)",
                    YamlPath = "stalwart:tls-cert", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN CERTIFICATE-----",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "tls-key", Label = "TLS Private Key (PEM)",
                    YamlPath = "stalwart:tls-key", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN PRIVATE KEY-----",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "expose-mode", Label = "Mail Ports",
                    YamlPath = "stalwart:expose-mode", Type = FormFieldType.Select,
                    DefaultValue = "LoadBalancer",
                    Options = ["LoadBalancer", "ClusterIp"],
                    HelpText = "A LoadBalancer gives the mail ports their own address, which is what an MX record and a PTR need. ClusterIp keeps them inside the cluster."
                },
                new ComponentFormField
                {
                    Key = "load-balancer-ip", Label = "LoadBalancer Address",
                    YamlPath = "stalwart:load-balancer-ip", Type = FormFieldType.Text,
                    Placeholder = "203.0.113.25",
                    DependsOnKey = "expose-mode", DependsOnValue = "LoadBalancer",
                    HelpText = "Requests a specific address, where the cloud provider honours one. Leave blank to take whatever is allocated."
                },
                new ComponentFormField
                {
                    // On the INSTALL form, not only the Mail tab, and that is the whole point of it
                    // being here. The load balancer is created by this install, and OpenStack cannot
                    // change a pool's protocol afterwards — so the annotation has to be in the manifest
                    // the first time the Service is applied or it never takes effect at all.
                    //
                    // It was originally only on the Mail tab, which is unreachable until the component
                    // is installed. A fresh install therefore had this off by default, created the
                    // balancer without it, and by the time the box could be ticked the pool existed and
                    // would not change. The setting was not merely easy to miss, it was unreachable.
                    Key = "proxy-protocol", Label = "LoadBalancer sends PROXY protocol",
                    YamlPath = "stalwart:proxy-protocol", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    DependsOnKey = "expose-mode", DependsOnValue = "LoadBalancer",
                    HelpText = "Turn this on now if the balancer will be configured to send the PROXY protocol header — it cannot be added later without recreating the load balancer, because OpenStack cannot change a pool's protocol. Without it the sending server's address is replaced by the balancer's, which makes SPF fail for every sender, leaves reverse DNS unresolvable, and lets one banned address refuse all mail. Those checks are suppressed while it is off and restored when it is on."
                },
                new ComponentFormField
                {
                    Key = "proxy-trusted-networks", Label = "Accept PROXY header from",
                    // Text, not a textarea: the catalog has no multi-line type, and the parser already
                    // splits on commas as well as newlines, so one line serves.
                    YamlPath = "stalwart:proxy-trusted-networks", Type = FormFieldType.Text,
                    Placeholder = "10.240.3.0/24, 10.240.4.0/24",
                    DependsOnKey = "proxy-protocol", DependsOnValue = "true",
                    HelpText = "Addresses or CIDRs, comma separated — the balancer's own subnet, never every private range and never the pod network. Two reasons: anything listed here can claim to be any sender, and Stalwart demands a PROXY header from every address it trusts on every port with no way to exempt one — so an entry reaching into the cluster stops the support mailbox, webmail and the admin interface connecting at all. Leave it blank and the protocol is not configured on either side, because this list is what enables it."
                },
                new ComponentFormField
                {
                    Key = "rspamd-enabled", Label = "Scan mail with rspamd",
                    YamlPath = "stalwart:rspamd-enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Hands every incoming message to rspamd over the milter protocol. Install the rspamd component first."
                },
                new ComponentFormField
                {
                    Key = "rspamd-host", Label = "rspamd Host",
                    YamlPath = "stalwart:rspamd-host", Type = FormFieldType.Text,
                    DefaultValue = "rspamd.rspamd.svc.cluster.local",
                    DependsOnKey = "rspamd-enabled", DependsOnValue = "true"
                },
                // High availability. Here rather than in the Mail tab because it decides what gets
                // installed — the datastore in config.json, the replica count, whether there is a local
                // volume at all — and those are install-time shapes, not day-to-day mail administration.
                new ComponentFormField
                {
                    Key = "ha-enabled", Label = "High Availability (multiple nodes)",
                    YamlPath = "stalwart:ha-enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Off, a single node keeps everything in an embedded RocksDB on one volume. On, the datastore moves to a shared PostgreSQL, message bodies to S3 and the nodes coordinate through Redis — all three are required, and an apply is blocked until they are set, because nodes that disagree about the shared datastore can corrupt it."
                },
                new ComponentFormField
                {
                    Key = "ha-replicas", Label = "Replicas",
                    YamlPath = "stalwart:ha-replicas", Type = FormFieldType.Number,
                    DefaultValue = "2",
                    DependsOnKey = "ha-enabled", DependsOnValue = "true",
                    HelpText = "Two or more. One replica with shared backends carries the cost of HA and none of the redundancy."
                },
                new ComponentFormField
                {
                    Key = "ha-database", Label = "Shared Datastore (PostgreSQL)",
                    YamlPath = "stalwart:ha-database", Type = FormFieldType.CnpgDatabase,
                    DependsOnKey = "ha-enabled", DependsOnValue = "true",
                    HelpText = "The CNPG database every node reads the configuration, mailboxes and indexes from. It replaces the embedded RocksDB in config.json, so the local volume is dropped."
                },
                new ComponentFormField
                {
                    Key = "ha-blob-store", Label = "Shared Blob Store (S3)",
                    YamlPath = "stalwart:ha-blob-store", Type = FormFieldType.StorageLink,
                    DependsOnKey = "ha-enabled", DependsOnValue = "true",
                    HelpText = "Where message bodies and attachments live. A local volume would strand them on whichever node received them."
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "stalwart:storage-size", Type = FormFieldType.Text,
                    DefaultValue = "20Gi",
                    HelpText = "Holds messages, indexes and the entire server configuration."
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "stalwart:storage-class", Type = FormFieldType.Text,
                    Placeholder = "Cluster default"
                }
            ],
            // Every field above is a stalwart: pseudo-path, so none of them merge into this YAML.
            // EntKube regenerates the whole manifest from the saved configuration before each
            // install, which is why there is nothing to render here — and why an install that
            // somehow reached kubectl with this text would fail loudly rather than deploy something
            // half-configured.
            DefaultValues = """
                # Replaced by EntKube with the rendered manifest once the mail server is configured
                # (hostname, storage, TLS and exposure are all projections of that configuration).
                """
        },

        new CatalogEntry
        {
            Key = "rspamd",
            DisplayName = "Rspamd (spam filter)",
            Description = "Spam and phishing filter for Stalwart, connected over the milter protocol. Uses the cluster's Redis for the Bayes classifier, greylisting, rate limits and reputation, so that state survives the pod and is shared if the filter is ever scaled out. The web UI shows per-message scores and the rules that fired.",
            Icon = "bi-shield-check",
            Category = "Mail",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "rspamd",
            DefaultReleaseName = "rspamd",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "controller-password", Label = "Web UI Password",
                    YamlPath = "rspamd:controller-password", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "RSPAMD_CONTROLLER_PASSWORD",
                    HelpText = "Protects the rspamd web UI, which can also retrain the classifier. Leave blank only if the UI is not published."
                },
                new ComponentFormField
                {
                    Key = "hostname", Label = "Web UI Hostname",
                    YamlPath = "rspamd:hostname", Type = FormFieldType.Text,
                    Placeholder = "rspamd.example.com",
                    StoreAsSecret = true, SecretName = "RSPAMD_HOSTNAME",
                    HelpText = "Publishes the web UI through the cluster gateway. Leave blank to keep it internal."
                },
                // Single sign-on for the web UI. rspamd itself has no OIDC — its controller authenticates
                // with a password and nothing else — so this puts an OIDC proxy in front of it inside the
                // same pod and has the controller trust loopback. The password stays as the credential for
                // anything reaching the controller directly.
                new ComponentFormField
                {
                    Key = "oidc-app-registration", Label = "Single Sign-On App Registration",
                    YamlPath = "rspamd:oidc-app-registration", Type = FormFieldType.OidcAppRegistrationSelector,
                    StoreAsSecret = true, SecretName = "RSPAMD_OIDC_APP_REGISTRATION",
                    HelpText = "Point straight at a stored identity provider (Microsoft Entra, …). EntKube fills the issuer, client ID and secret from it — with the provider-correct audience and scopes — on every apply. Register this redirect URI at the provider: https://<Web UI Hostname>/oauth2/callback. Takes precedence over the realm and the manual fields below."
                },
                new ComponentFormField
                {
                    Key = "oidc-realm", Label = "Single Sign-On Realm",
                    YamlPath = "rspamd:oidc-realm", Type = FormFieldType.KeycloakRealmSelector,
                    StoreAsSecret = true, SecretName = "RSPAMD_OIDC_REALM",
                    HelpText = "Pick a realm on this cluster's Keycloak and EntKube registers the client for you — issuer, client ID, secret and redirect URI, kept correct on every apply. Leave it unset to point at an identity provider elsewhere using the three fields below."
                },
                new ComponentFormField
                {
                    Key = "oidc-issuer", Label = "Single Sign-On Issuer URL",
                    YamlPath = "rspamd:oidc-issuer", Type = FormFieldType.Text,
                    Placeholder = "https://sso.example.com/realms/mail",
                    StoreAsSecret = true, SecretName = "RSPAMD_OIDC_ISSUER",
                    HelpText = "Only for an identity provider EntKube does not manage — filled in automatically when a realm is selected above. Leave everything blank to keep password-only login. Either way this needs the Web UI Hostname, because the sign-in round trip needs a public address to return to."
                },
                new ComponentFormField
                {
                    Key = "oidc-client-id", Label = "Single Sign-On Client ID",
                    YamlPath = "rspamd:oidc-client-id", Type = FormFieldType.Text,
                    Placeholder = "rspamd",
                    StoreAsSecret = true, SecretName = "RSPAMD_OIDC_CLIENT_ID",
                    HelpText = "A confidential client registered with that issuer, whose redirect URI is https://<web UI hostname>/oauth2/callback."
                },
                new ComponentFormField
                {
                    Key = "oidc-client-secret", Label = "Single Sign-On Client Secret",
                    YamlPath = "rspamd:oidc-client-secret", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = RspamdManifestBuilder.SsoClientSecretName,
                    HelpText = "That client's secret. Stored in the tenant vault and synced into the Secret the proxy reads."
                },
                new ComponentFormField
                {
                    Key = "oidc-email-domain", Label = "Allowed Email Domain",
                    YamlPath = "rspamd:oidc-email-domain", Type = FormFieldType.Text,
                    DefaultValue = "*",
                    StoreAsSecret = true, SecretName = "RSPAMD_OIDC_EMAIL_DOMAIN",
                    HelpText = "Restricts who may sign in to addresses in this domain. * accepts anyone the issuer authenticates, which is only as narrow as the client's own access rules."
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "rspamd:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    StoreAsSecret = true, SecretName = "RSPAMD_CLUSTER_ISSUER"
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "rspamd:storage-size", Type = FormFieldType.Text,
                    DefaultValue = "2Gi",
                    StoreAsSecret = true, SecretName = "RSPAMD_STORAGE_SIZE"
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "rspamd:storage-class", Type = FormFieldType.Text,
                    Placeholder = "Cluster default",
                    StoreAsSecret = true, SecretName = "RSPAMD_STORAGE_CLASS"
                }
            ],
            DefaultValues = """
                # Replaced by EntKube with the rendered manifest. The optional settings (Redis
                # password, web UI password) have to be absent rather than empty when unset, which a
                # substituted template cannot express — so the manifest is generated, not patched.
                """
        },

        new CatalogEntry
        {
            Key = "roundcube",
            DisplayName = "Roundcube (webmail)",
            Description = "Full-featured webmail for Stalwart, published through the cluster's gateway. This is the client that carries single sign-on: it performs the OpenID Connect login against Keycloak and then authenticates to IMAP and SMTP with XOAUTH2, so the mail server validates the token itself and never sees a password.",
            Icon = "bi-envelope-open",
            Category = "Mail",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "roundcube",
            DefaultReleaseName = "roundcube",
            RequiresOneOf =
            [
                new DependencyRequirement
                {
                    Label = "Ingress Controller",
                    Options = ["traefik", "istio"]
                }
            ],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "hostname", Label = "Public Hostname",
                    YamlPath = "roundcube:hostname", Type = FormFieldType.Text,
                    Placeholder = "webmail.example.com",
                    StoreAsSecret = true, SecretName = "RC_HOSTNAME"
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "roundcube:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    StoreAsSecret = true, SecretName = "RC_CLUSTER_ISSUER"
                },
                new ComponentFormField
                {
                    Key = "imap-host", Label = "IMAP Host",
                    YamlPath = "roundcube:imap-host", Type = FormFieldType.Text,
                    DefaultValue = "tls://stalwart.stalwart.svc.cluster.local",
                    StoreAsSecret = true, SecretName = "RC_IMAP_HOST",
                    HelpText = "The mail server's IMAP endpoint. The in-cluster Service name is the default; use the public mail hostname instead if you would rather the certificate verified."
                },
                new ComponentFormField
                {
                    Key = "imap-port", Label = "IMAP Port",
                    YamlPath = "roundcube:imap-port", Type = FormFieldType.Number,
                    DefaultValue = "143",
                    StoreAsSecret = true, SecretName = "RC_IMAP_PORT"
                },
                new ComponentFormField
                {
                    Key = "smtp-host", Label = "SMTP Host",
                    YamlPath = "roundcube:smtp-host", Type = FormFieldType.Text,
                    DefaultValue = "tls://stalwart.stalwart.svc.cluster.local",
                    StoreAsSecret = true, SecretName = "RC_SMTP_HOST"
                },
                new ComponentFormField
                {
                    Key = "smtp-port", Label = "SMTP Port",
                    YamlPath = "roundcube:smtp-port", Type = FormFieldType.Number,
                    DefaultValue = "587",
                    StoreAsSecret = true, SecretName = "RC_SMTP_PORT"
                },
                new ComponentFormField
                {
                    Key = "auth-mode", Label = "Sign-in",
                    YamlPath = "roundcube:auth-mode", Type = FormFieldType.Select,
                    DefaultValue = "Password",
                    Options = ["Password", "Oidc"],
                    StoreAsSecret = true, SecretName = "RC_AUTH_MODE",
                    HelpText = "OIDC requires the mail server's own authentication to be set to OIDC as well — the token Roundcube forwards is only accepted by a server that validates that issuer."
                },
                new ComponentFormField
                {
                    Key = "oidc-app-registration", Label = "OIDC App Registration",
                    YamlPath = "roundcube:oidc-app-registration", Type = FormFieldType.OidcAppRegistrationSelector,
                    StoreAsSecret = true, SecretName = "RC_OIDC_APP_REGISTRATION",
                    HelpText = "Point straight at a stored identity provider (Microsoft Entra, …). EntKube fills the issuer, client ID and secret from it — with the provider-correct audience and scopes — on every apply. Register this redirect URI at the provider: https://<Web UI Hostname>/index.php/login/oauth. Takes precedence over the realm and the manual fields below.",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc"
                },
                new ComponentFormField
                {
                    Key = "oidc-realm", Label = "Keycloak Realm",
                    YamlPath = "roundcube:oidc-realm", Type = FormFieldType.KeycloakRealmSelector,
                    StoreAsSecret = true, SecretName = "RC_OIDC_REALM",
                    HelpText = "Pick a realm on this cluster's Keycloak and EntKube registers the webmail client for you, with the redirect URI Roundcube actually uses. Leave unset to configure an external provider by hand below.",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc"
                },
                new ComponentFormField
                {
                    Key = "oidc-issuer", Label = "Keycloak Realm URL",
                    YamlPath = "roundcube:oidc-issuer", Type = FormFieldType.Text,
                    Placeholder = "https://login.example.com/auth/realms/mail",
                    StoreAsSecret = true, SecretName = "RC_OIDC_ISSUER",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc"
                },
                new ComponentFormField
                {
                    Key = "oidc-client-id", Label = "OAuth Client ID",
                    YamlPath = "roundcube:oidc-client-id", Type = FormFieldType.Text,
                    Placeholder = "roundcube",
                    StoreAsSecret = true, SecretName = "RC_OIDC_CLIENT_ID",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc",
                    HelpText = "A confidential client in Keycloak whose redirect URI is https://<hostname>/index.php/login/oauth."
                },
                new ComponentFormField
                {
                    Key = "oidc-client-secret", Label = "OAuth Client Secret",
                    YamlPath = "roundcube:oidc-client-secret", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "ROUNDCUBEMAIL_OAUTH_CLIENT_SECRET",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc"
                },
                new ComponentFormField
                {
                    Key = "oidc-provider-name", Label = "Sign-in Button Label",
                    YamlPath = "roundcube:oidc-provider-name", Type = FormFieldType.Text,
                    DefaultValue = "Single sign-on",
                    StoreAsSecret = true, SecretName = "RC_OIDC_PROVIDER_NAME",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc"
                },
                new ComponentFormField
                {
                    Key = "oidc-skip-form", Label = "Skip the login form",
                    YamlPath = "roundcube:oidc-skip-form", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    StoreAsSecret = true, SecretName = "RC_OIDC_SKIP_FORM",
                    DependsOnKey = "auth-mode", DependsOnValue = "Oidc",
                    HelpText = "Sends users straight to Keycloak. Leave off while setting SSO up, so a password login is still available if the flow breaks."
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "roundcube:storage-size", Type = FormFieldType.Text,
                    DefaultValue = "2Gi",
                    StoreAsSecret = true, SecretName = "RC_STORAGE_SIZE",
                    HelpText = "Holds the SQLite database of user preferences, contacts and the OAuth cache."
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "roundcube:storage-class", Type = FormFieldType.Text,
                    Placeholder = "Cluster default",
                    StoreAsSecret = true, SecretName = "RC_STORAGE_CLASS"
                }
            ],
            DefaultValues = """
                # Replaced by EntKube with the rendered manifest once the webmail is configured.
                """
        },

        new CatalogEntry
        {
            Key = "snappymail",
            DisplayName = "SnappyMail (webmail)",
            Description = "Lightweight webmail for Stalwart, published through the cluster's gateway. Signs in with a username and password checked by the mail server. Its OIDC support is partial and built around Nextcloud, so choose Roundcube instead when single sign-on matters.",
            Icon = "bi-envelope",
            Category = "Mail",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "snappymail",
            DefaultReleaseName = "snappymail",
            RequiresOneOf =
            [
                new DependencyRequirement
                {
                    Label = "Ingress Controller",
                    Options = ["traefik", "istio"]
                }
            ],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "hostname", Label = "Public Hostname",
                    YamlPath = "snappymail:hostname", Type = FormFieldType.Text,
                    Placeholder = "mail.example.com",
                    StoreAsSecret = true, SecretName = "SM_HOSTNAME"
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "snappymail:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    StoreAsSecret = true, SecretName = "SM_CLUSTER_ISSUER"
                },
                new ComponentFormField
                {
                    Key = "imap-host", Label = "IMAP Host",
                    YamlPath = "snappymail:imap-host", Type = FormFieldType.Text,
                    DefaultValue = "stalwart.stalwart.svc.cluster.local",
                    StoreAsSecret = true, SecretName = "SM_IMAP_HOST"
                },
                new ComponentFormField
                {
                    Key = "imap-port", Label = "IMAP Port",
                    YamlPath = "snappymail:imap-port", Type = FormFieldType.Number,
                    DefaultValue = "143",
                    StoreAsSecret = true, SecretName = "SM_IMAP_PORT"
                },
                new ComponentFormField
                {
                    Key = "smtp-host", Label = "SMTP Host",
                    YamlPath = "snappymail:smtp-host", Type = FormFieldType.Text,
                    DefaultValue = "stalwart.stalwart.svc.cluster.local",
                    StoreAsSecret = true, SecretName = "SM_SMTP_HOST"
                },
                new ComponentFormField
                {
                    Key = "smtp-port", Label = "SMTP Port",
                    YamlPath = "snappymail:smtp-port", Type = FormFieldType.Number,
                    DefaultValue = "587",
                    StoreAsSecret = true, SecretName = "SM_SMTP_PORT"
                },
                new ComponentFormField
                {
                    Key = "storage-size", Label = "Storage Size",
                    YamlPath = "snappymail:storage-size", Type = FormFieldType.Text,
                    DefaultValue = "2Gi",
                    StoreAsSecret = true, SecretName = "SM_STORAGE_SIZE"
                },
                new ComponentFormField
                {
                    Key = "storage-class", Label = "Storage Class",
                    YamlPath = "snappymail:storage-class", Type = FormFieldType.Text,
                    Placeholder = "Cluster default",
                    StoreAsSecret = true, SecretName = "SM_STORAGE_CLASS"
                }
            ],
            DefaultValues = """
                # Replaced by EntKube with the rendered manifest once the webmail is configured.
                """
        },

        // ── Registry ──

        new CatalogEntry
        {
            Key = "harbor",
            DisplayName = "Harbor",
            Description = "Open-source container registry with role-based access control, image signing, vulnerability scanning, and S3-compatible artifact storage. Requires a CNPG database and optionally an S3 bucket for production use.",
            Icon = "bi-box-seam",
            Category = "Registry",
            HelmRepoUrl = "https://helm.goharbor.io",
            HelmChartName = "harbor",
            // Chart 1.19.2 is Harbor 2.15.2. The pair matters: Harbor migrates its schema forward only,
            // so the appVersion behind this pin decides which databases it can be pointed at. When this
            // moves, move HarborService.HarborSchemaVersion with it — there is a test that says so.
            HelmChartVersion = "1.19.2",
            DefaultNamespace = "harbor",
            DefaultReleaseName = "harbor",
            // Very heavy: core, registry, jobservice, portal, trivy, database, redis.
            InstallTimeout = "30m0s",
            Dependencies = ["cert-manager", "letsencrypt-issuer", "cloudnative-pg"],
            // Harbor is two Services behind one hostname, not one: the core API (which also serves
            // the registry's own /v2/ endpoints and the token service) and the portal that serves
            // the UI. The chart's nginx exists to split them, and EntKube does not install it —
            // these are the rules its HTTPRoute carries instead. Mirrors the chart's own
            // templates/gateway-apis/route.yaml, which is the definition of correct here.
            RouteBackends =
            [
                new RouteBackend(["/api/", "/service/", "/v2/", "/c/"], "{fullname}-core", 80),
                new RouteBackend(["/"], "{fullname}-portal", 80)
            ],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "cnpg-database", Label = "Database",
                    YamlPath = "harbor:database-id", Type = FormFieldType.CnpgDatabase,
                    HelpText = "Managed PostgreSQL database (credentials injected as Helm values at install time)"
                },
                new ComponentFormField
                {
                    Key = "storage-link", Label = "S3 Storage",
                    YamlPath = "harbor:storage-link-id", Type = FormFieldType.StorageLink,
                    HelpText = "S3-compatible bucket for registry artifact storage (optional — uses PVC when not set)"
                },
                new ComponentFormField
                {
                    Key = "redis-endpoint", Label = "Redis",
                    YamlPath = "harbor:redis-endpoint", Type = FormFieldType.RedisSelector,
                    Placeholder = "redis.redis.svc.cluster.local:6379",
                    HelpText = "Point Harbor at a Redis already running on this cluster instead of the one the "
                        + "chart would start for itself. Picking one EntKube manages fills in its password too. "
                        + "Harbor claims databases 0, 1, 2 and 5 on whichever Redis it is given — the core index "
                        + "is fixed at 0 by Harbor and cannot be moved — and it speaks to a single address or a "
                        + "sentinel set, never to a sharded Redis Cluster. Leave empty to keep Harbor's own Redis."
                },
                new ComponentFormField
                {
                    Key = "redis-password", Label = "Redis Password",
                    YamlPath = "redis.external.password", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "harbor-redis-password",
                    HelpText = "Stored in the vault and injected at install time. Only needed for a Redis EntKube "
                        + "does not manage — for a managed one the vaulted password is resolved automatically. "
                        + "Leave blank for a Redis with no authentication, or to keep the password already stored."
                },
                new ComponentFormField
                {
                    Key = "admin-password", Label = "Admin Password",
                    YamlPath = "harborAdminPassword", Type = FormFieldType.Password,
                    Placeholder = "Strong password for the Harbor admin account",
                    HelpText = "Stored in vault and injected at install time",
                    StoreAsSecret = true,
                    SecretName = "HARBOR_ADMIN_PASSWORD"
                },
                new ComponentFormField
                {
                    Key = "hostname", Label = "Public Hostname",
                    YamlPath = "harbor:hostname", Type = FormFieldType.Text,
                    Placeholder = "registry.example.com",
                    HelpText = "Creates an HTTPRoute and Certificate for external access"
                },
                new ComponentFormField
                {
                    Key = "tls-mode", Label = "TLS Mode",
                    YamlPath = "harbor:tls-mode", Type = FormFieldType.Select,
                    DefaultValue = "ClusterIssuer",
                    Options = ["ClusterIssuer", "Manual"]
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer", Label = "Cluster Issuer",
                    YamlPath = "harbor:cluster-issuer", Type = FormFieldType.ClusterIssuer,
                    DefaultValue = "letsencrypt-prod",
                    HelpText = "cert-manager ClusterIssuer to issue the TLS certificate",
                    DependsOnKey = "tls-mode", DependsOnValue = "ClusterIssuer"
                },
                new ComponentFormField
                {
                    Key = "tls-cert", Label = "TLS Certificate (PEM)",
                    YamlPath = "harbor:tls-cert", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN CERTIFICATE-----",
                    HelpText = "Full certificate chain in PEM format",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "tls-key", Label = "TLS Private Key (PEM)",
                    YamlPath = "harbor:tls-key", Type = FormFieldType.Password,
                    Placeholder = "-----BEGIN PRIVATE KEY-----",
                    HelpText = "Private key in PEM format",
                    DependsOnKey = "tls-mode", DependsOnValue = "Manual"
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "core.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "core.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                },
                // Hidden secret-backed fields — injected programmatically by HarborService,
                // not entered by the user. InjectSecretsIntoValuesAsync picks these up at install time.
                new ComponentFormField
                {
                    Key = "harbor-db-password", Label = "DB Password",
                    YamlPath = "database.external.password", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "harbor-db-password", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "harbor-s3-access-key", Label = "S3 Access Key",
                    YamlPath = "persistence.imageChartStorage.s3.accesskey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "harbor-s3-access-key", Hidden = true
                },
                new ComponentFormField
                {
                    Key = "harbor-s3-secret-key", Label = "S3 Secret Key",
                    YamlPath = "persistence.imageChartStorage.s3.secretkey", Type = FormFieldType.Password,
                    StoreAsSecret = true, SecretName = "harbor-s3-secret-key", Hidden = true
                }
            ],
            DefaultValues = """
                # The chart's bundled nginx proxy — the one that splits /api/, /v2/ and /c/ off from
                # the portal — is skipped only for expose.type "ingress" and "route". EntKube publishes
                # Harbor through the cluster's existing gateway and does that split itself, in the
                # HTTPRoute it owns (see the RouteBackends above), so nginx would be a second proxy
                # sitting in front of the first one for no gain.
                #
                # "ingress" rather than "route": "route" makes the chart write its own HTTPRoute for
                # this same hostname, and two descriptions of one hostname is exactly the fight this
                # codebase refuses everywhere else — whichever applied last wins. The Ingress left
                # behind instead is pinned to an IngressClass no controller serves, so it carries no
                # traffic. Its host, and externalURL, are written by EntKube from the configured
                # hostname; the values here are only placeholders for a component with none yet.
                expose:
                  type: ingress
                  tls:
                    enabled: false
                  ingress:
                    className: entkube-unused
                    hosts:
                      core: registry.example.com

                externalURL: https://registry.example.com

                # Use internal Postgres by default; overridden to 'external' by HarborService
                # when a CNPG database is configured.
                database:
                  type: internal

                # Harbor runs its own Redis by default; overridden to 'external' by HarborService
                # when the component is pointed at a Redis already on the cluster.
                redis:
                  type: internal

                persistence:
                  enabled: true
                  resourcePolicy: "keep"
                  # Storage type defaults to filesystem; overridden to 's3' by HarborService
                  # when a StorageLink is configured.
                  imageChartStorage:
                    type: filesystem
                    disableredirect: false

                core:
                  resources:
                    requests:
                      cpu: 100m
                      memory: 256Mi
                """
        },

        // ── Messaging ──

        new CatalogEntry
        {
            Key = "rabbitmq-cluster-operator",
            DisplayName = "RabbitMQ Cluster Operator",
            Description = "Kubernetes operator that manages RabbitMQ broker clusters. Provisions RabbitmqCluster CRDs as StatefulSets with automatic secret generation, persistent storage, and cluster health conditions. Installed via the official GitHub release manifest. Requires cert-manager for webhook TLS certificate management.",
            Icon = "bi-collection",
            Category = "Messaging",
            ComponentType = "ManifestUrl",
            HelmRepoUrl = "https://github.com/rabbitmq/cluster-operator/releases/latest/download/cluster-operator.yml",
            HelmChartName = "",
            DefaultNamespace = "rabbitmq-system",
            DefaultReleaseName = "rabbitmq-cluster-operator",
            DetectionCrds = ["rabbitmqclusters.rabbitmq.com"],
            // The release manifest (v2.23.x) ships a cert-manager Issuer and Certificate for the
            // operator's webhooks: without cert-manager the apply fails on those kinds, and the
            // webhooks never get a CA to serve with.
            Dependencies = ["cert-manager"],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "argo-cd",
            DisplayName = "Argo CD",
            Description = "Declarative GitOps continuous delivery for Kubernetes. Continuously reconciles the live cluster state against manifests in Git, exposing each app as an Application custom resource with sync and health status. Optional for EntKube — when present, EntKube can read its Applications to enrich deployment discovery.",
            Icon = "bi-arrow-repeat",
            Category = "GitOps",
            HelmRepoUrl = "https://argoproj.github.io/argo-helm",
            HelmChartName = "argo-cd",
            DefaultNamespace = "argocd",
            DefaultReleaseName = "argocd",
            DetectionCrds = ["applications.argoproj.io", "appprojects.argoproj.io"],
            FormFields = [],
            DefaultValues = """
                # Argo CD Helm values — see https://github.com/argoproj/argo-helm for the full reference.
                # To publish the API server behind your ingress/gateway (with TLS terminated upstream),
                # set configs.params."server.insecure": true and add a Gateway/HTTPRoute or ingress.
                configs:
                  params:
                    server.insecure: false
                """
        },

        new CatalogEntry
        {
            Key = "rabbitmq-messaging-topology-operator",
            DisplayName = "RabbitMQ Messaging Topology Operator",
            Description = "Manages RabbitMQ topology objects (vhosts, queues, exchanges, bindings, policies, users, permissions) as Kubernetes CRDs. Requires cert-manager for webhook TLS certificate management.",
            Icon = "bi-diagram-3",
            Category = "Messaging",
            ComponentType = "ManifestUrl",
            HelmRepoUrl = "https://github.com/rabbitmq/messaging-topology-operator/releases/latest/download/messaging-topology-operator-with-certmanager.yaml",
            HelmChartName = "",
            DefaultNamespace = "rabbitmq-system",
            DefaultReleaseName = "rabbitmq-topology-operator",
            // The topology operator registers the messaging-topology CRDs. Any one of
            // these being present means the operator is installed.
            DetectionCrds =
            [
                "queues.rabbitmq.com",
                "exchanges.rabbitmq.com",
                "bindings.rabbitmq.com",
                "users.rabbitmq.com",
                "vhosts.rabbitmq.com",
                "permissions.rabbitmq.com"
            ],
            Dependencies = ["rabbitmq-cluster-operator", "cert-manager"],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "strimzi-kafka-operator",
            DisplayName = "Strimzi Kafka Operator",
            Description = "Kubernetes operator that runs Apache Kafka (KRaft mode, no ZooKeeper). Manages Kafka and KafkaNodePool CRDs. Install this first, then add the 'Apache Kafka Cluster' component. Provides the self-hosted streaming backend for Grafana Mimir's ingest-storage architecture.",
            Icon = "bi-hdd-stack",
            Category = "Messaging",
            ComponentType = "HelmChart",
            HelmRepoUrl = "https://strimzi.io/charts/",
            HelmChartName = "strimzi-kafka-operator",
            HelmChartVersion = "1.1.0",
            DefaultNamespace = "kafka",
            DefaultReleaseName = "strimzi-kafka-operator",
            FormFields = [],
            DefaultValues = """
                # Watch all namespaces so a single shared operator reconciles Kafka
                # clusters wherever they live (the Kafka Cluster component installs into
                # this same 'kafka' namespace by default).
                watchAnyNamespace: true

                # Make every pod the operator creates (Kafka brokers, entity operator)
                # compliant with the "restricted" Pod Security Standard out of the box.
                extraEnvs:
                  - name: STRIMZI_POD_SECURITY_PROVIDER_CLASS
                    value: restricted

                # The chart ships empty securityContext/podSecurityContext, so apply the
                # restricted baseline to the operator pod itself. The operator is a static
                # controller and runs fine as non-root.
                podSecurityContext:
                  runAsNonRoot: true
                  seccompProfile:
                    type: RuntimeDefault
                securityContext:
                  allowPrivilegeEscalation: false
                  runAsNonRoot: true
                  capabilities:
                    drop: ["ALL"]
                  seccompProfile:
                    type: RuntimeDefault
                """
        },

        // ── Cache ──

        new CatalogEntry
        {
            Key = "redis-operator",
            DisplayName = "Redis Operator (OT-Container-Kit)",
            Description = "Kubernetes operator for Redis clusters by OT-Container-Kit. Manages RedisCluster CRDs (redis.redis.opstreelabs.in/v1beta2) as sharded StatefulSets with persistence, Prometheus metrics via a sidecar exporter, and built-in auth via pre-provisioned Secrets.",
            Icon = "bi-lightning-charge",
            Category = "Cache",
            ComponentType = "HelmChart",
            HelmRepoUrl = "https://ot-container-kit.github.io/helm-charts/",
            HelmChartName = "redis-operator",
            // Pinned because per-app Redis users depend on how this operator builds the pods: the
            // include it mounts for extra redis.conf lines, the container it names, and the labels
            // EntKube finds leaders and followers by. Unpinned, every install got whatever chart was
            // newest that day, so the same RedisCluster could behave differently on two clusters.
            // 0.27.0 is the version the per-app-user mechanism was verified against on kind.
            HelmChartVersion = "0.27.0",
            DefaultNamespace = "redis-operator",
            DefaultReleaseName = "redis-operator",
            FormFields = [],
            // This chart ships empty securityContext/podSecurityContext by default,
            // so apply the full baseline. The operator is a static controller and runs
            // fine as non-root; read-only rootfs is left off per house policy.
            DefaultValues = """
                podSecurityContext:
                  runAsNonRoot: true
                  runAsUser: 1000
                  runAsGroup: 1000
                  seccompProfile:
                    type: RuntimeDefault
                securityContext:
                  runAsNonRoot: true
                  allowPrivilegeEscalation: false
                  capabilities:
                    drop: ["ALL"]
                  seccompProfile:
                    type: RuntimeDefault
                """
        },

        // ── Search ──

        new CatalogEntry
        {
            Key = "eck-operator",
            DisplayName = "Elastic Cloud on Kubernetes (ECK)",
            Description = "Elastic's Kubernetes operator for the Elastic Stack. Reconciles Elasticsearch and Kibana custom resources into StatefulSets and Deployments, and issues the cluster's certificates and the built-in 'elastic' user. Install this first; the Elasticsearch clusters, their node tiers and their index lifecycle policies are then created under Services › Search.",
            Icon = "bi-search",
            Category = "Search",
            ComponentType = "HelmChart",
            HelmRepoUrl = "https://helm.elastic.co",
            HelmChartName = "eck-operator",
            HelmChartVersion = "3.5.0",
            DefaultNamespace = "elastic-system",
            DefaultReleaseName = "elastic-operator",
            // The operator registers these. Either being present means ECK is installed, including
            // when somebody applied the all-in-one manifest rather than the chart.
            DetectionCrds =
            [
                "elasticsearches.elasticsearch.k8s.elastic.co",
                "kibanas.kibana.k8s.elastic.co"
            ],
            ConfiguredIn = new ServicesSection("search", "Services › Search"),
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-crds", Label = "Install CRDs",
                    YamlPath = "installCRDs", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Turn this off only when the ECK CRDs are already installed cluster-wide by someone else — uninstalling a chart that owns them takes every Elasticsearch with it."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "150Mi", Placeholder = "e.g. 150Mi, 512Mi"
                },
                new ComponentFormField
                {
                    Key = "cpu-limit", Label = "CPU Limit",
                    YamlPath = "resources.limits.cpu", Type = FormFieldType.Text,
                    DefaultValue = "1", Placeholder = "e.g. 1, 2"
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "1Gi", Placeholder = "e.g. 1Gi, 2Gi",
                    HelpText = "The operator caches every resource it watches, so its memory grows with the number of Elastic resources and namespaces — not with the size of the clusters it manages."
                },
                new ComponentFormField
                {
                    Key = "max-concurrent-reconciles", Label = "Concurrent Reconciles",
                    YamlPath = "config.maxConcurrentReconciles", Type = FormFieldType.Number,
                    DefaultValue = "3",
                    HelpText = "How many Elastic resources the operator reconciles at once. Raising it speeds up a fleet of clusters and raises the operator's own CPU and API-server load."
                }
            ],
            DefaultValues = """
                # ECK operator — see https://www.elastic.co/docs/deploy-manage/deploy/cloud-on-k8s
                #
                # By default the operator watches every namespace. To confine it, set either
                # managedNamespaces (a fixed list) or managedNamespaceSelector (by namespace label) —
                # the two are mutually exclusive, and confining it is also the cheapest way to hold
                # the operator's own memory down on a large cluster:
                #
                # managedNamespaces: ["elastic-system", "search"]

                installCRDs: true

                resources:
                  requests:
                    cpu: 100m
                    memory: 150Mi
                  limits:
                    cpu: 1
                    memory: 1Gi

                # The chart's own defaults, restated so they are visible and survive an edit.
                podSecurityContext:
                  runAsNonRoot: true
                securityContext:
                  allowPrivilegeEscalation: false
                  readOnlyRootFilesystem: true
                  runAsNonRoot: true
                  capabilities:
                    drop: ["ALL"]

                config:
                  # Reconcile a handful of Elastic resources in parallel.
                  maxConcurrentReconciles: 3
                  # Metrics are off by default; set a port and scrape it if you want operator metrics.
                  metrics:
                    port: "0"
                """
        },

        // ── Virtualization ──
        //
        // KubeVirt ships no official Helm chart. Upstream installs it as two release assets — the
        // operator, then a KubeVirt resource telling the operator to deploy — and CDI the same way.
        // So each is a pinned ManifestUrl for the operator plus a Manifest for its custom resource,
        // which is also where the knobs an operator actually turns live.

        new CatalogEntry
        {
            Key = "kubevirt-operator",
            DisplayName = "KubeVirt Operator",
            Description = "Installs virt-operator, which runs virtual machines as pods next to containers. Install this first, then add the 'KubeVirt' component that tells the operator to deploy: the VirtualMachine resource types appear only once that deploy is under way, a few minutes after. Installed from the official GitHub release manifest.",
            Icon = "bi-pc-display",
            Category = "Virtualization",
            ComponentType = "ManifestUrl",
            // Pinned: for a ManifestUrl the URL is the version (see ComponentLifecycleService), so
            // bumping KubeVirt is bumping this tag.
            HelmRepoUrl = "https://github.com/kubevirt/kubevirt/releases/download/v1.9.1/kubevirt-operator.yaml",
            HelmChartName = "",
            DefaultNamespace = "kubevirt",
            DefaultReleaseName = "kubevirt-operator",
            DetectionCrds = ["kubevirts.kubevirt.io"],
            // The release REQUIRES virt-operator on a node labelled control-plane or master. A managed
            // cluster (Gardener, EKS, AKS, GKE) runs its control plane elsewhere and has no such node,
            // so the operator stayed Pending and nothing else of KubeVirt ever deployed. Keep the
            // preference — a self-managed cluster still puts it on the control plane, whose taints the
            // manifest already tolerates — and drop the requirement.
            ManifestPatches =
            [
                new ManifestPatch("apps", "v1", "Deployment", "virt-operator",
                    """
                    - op: remove
                      path: /spec/template/spec/affinity/nodeAffinity/requiredDuringSchedulingIgnoredDuringExecution
                    - op: replace
                      path: /spec/template/spec/affinity/nodeAffinity/preferredDuringSchedulingIgnoredDuringExecution
                      value:
                        - weight: 100
                          preference:
                            matchExpressions:
                              - key: node-role.kubernetes.io/control-plane
                                operator: Exists
                        - weight: 50
                          preference:
                            matchExpressions:
                              - key: node-role.kubernetes.io/worker
                                operator: DoesNotExist
                    """,
                    "virt-operator prefers control-plane nodes instead of requiring them")
            ],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "kubevirt",
            DisplayName = "KubeVirt",
            Description = "Deploys KubeVirt itself — virt-api, virt-controller and the virt-handler DaemonSet on every node — by applying the KubeVirt resource the operator watches. Nodes need hardware virtualization (/dev/kvm): bare metal, or cloud VMs with nested virtualization enabled. Without it, x86 nodes can use software emulation, which works but is slow; ARM (arm64) nodes cannot, because KubeVirt supports only host-passthrough CPUs there, and that needs /dev/kvm. Virtual machines are then created under Services › Virtual Machines.",
            Icon = "bi-pc-display-horizontal",
            Category = "Virtualization",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "kubevirt",
            DefaultReleaseName = "kubevirt",
            Dependencies = ["kubevirt-operator"],
            // kubevirts.kubevirt.io ships with the operator, so CRD presence would report KubeVirt
            // deployed before anything has been. A live KubeVirt instance is what says it has.
            DetectionResource = new DetectionResource("kubevirt.io", "v1", "kubevirts"),
            ConfiguredIn = new ServicesSection("virtual-machines", "Services › Virtual Machines"),
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "use-emulation", Label = "Software emulation",
                    YamlPath = "spec.configuration.developerConfiguration.useEmulation",
                    Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Run VMs without /dev/kvm (QEMU TCG). x86 nodes only: on ARM (arm64) nodes KubeVirt allows only host-passthrough CPUs, which need /dev/kvm, so VMs never start. Expect VMs to be several times slower."
                }
            ],
            DefaultValues = """
                apiVersion: kubevirt.io/v1
                kind: KubeVirt
                metadata:
                  name: kubevirt
                  namespace: kubevirt
                spec:
                  certificateRotateStrategy: {}
                  configuration:
                    developerConfiguration:
                      useEmulation: false
                      featureGates: []
                  customizeComponents: {}
                  imagePullPolicy: IfNotPresent
                  # Without this, virt-operator REQUIRES a control-plane node for virt-api and
                  # virt-controller, and a managed cluster (Gardener, EKS, AKS, GKE) has none: the
                  # operator runs, the rest stays Pending. Stating any placement replaces that default,
                  # so this states KubeVirt's own preference without the requirement.
                  infra:
                    nodePlacement:
                      affinity:
                        nodeAffinity:
                          preferredDuringSchedulingIgnoredDuringExecution:
                            - weight: 100
                              preference:
                                matchExpressions:
                                  - key: node-role.kubernetes.io/control-plane
                                    operator: Exists
                      tolerations:
                        - key: node-role.kubernetes.io/control-plane
                          operator: Exists
                          effect: NoSchedule
                  # Removing this component deletes this resource, which tears KubeVirt down. Refuse
                  # while any VirtualMachine or VirtualMachineInstance still exists, rather than
                  # stopping every VM on the cluster as a side effect of an uninstall.
                  uninstallStrategy: BlockUninstallIfWorkloadsExist
                  # Move running VMs onto the new virt-launcher during a KubeVirt upgrade instead of
                  # leaving them on the old one until somebody restarts them.
                  workloadUpdateStrategy:
                    workloadUpdateMethods:
                      - LiveMigrate
                """
        },

        new CatalogEntry
        {
            Key = "kubevirt-cdi-operator",
            DisplayName = "Containerized Data Importer (CDI) Operator",
            Description = "Installs the CDI CRDs and cdi-operator. CDI fills a VM's disk from an HTTP URL, a container registry or another volume, so a virtual machine can boot from a cloud image without anyone preparing a PersistentVolume by hand. Install this, then the 'Containerized Data Importer' component.",
            Icon = "bi-device-hdd",
            Category = "Virtualization",
            ComponentType = "ManifestUrl",
            HelmRepoUrl = "https://github.com/kubevirt/containerized-data-importer/releases/download/v1.66.1/cdi-operator.yaml",
            HelmChartName = "",
            DefaultNamespace = "cdi",
            DefaultReleaseName = "kubevirt-cdi-operator",
            DetectionCrds = ["cdis.cdi.kubevirt.io"],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "kubevirt-cdi",
            DisplayName = "Containerized Data Importer (CDI)",
            Description = "Deploys CDI's API server, controller and upload proxy by applying the CDI resource the operator watches. Required to give a virtual machine a disk imported from a cloud image under Services › Virtual Machines.",
            Icon = "bi-device-hdd-fill",
            Category = "Virtualization",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "cdi",
            DefaultReleaseName = "kubevirt-cdi",
            Dependencies = ["kubevirt-cdi-operator"],
            // Same reasoning as KubeVirt: the CRD comes with the operator, the instance is the deploy.
            DetectionResource = new DetectionResource("cdi.kubevirt.io", "v1beta1", "cdis"),
            ConfiguredIn = new ServicesSection("virtual-machines", "Services › Virtual Machines"),
            FormFields = [],
            DefaultValues = """
                apiVersion: cdi.kubevirt.io/v1beta1
                kind: CDI
                metadata:
                  name: cdi
                spec:
                  config:
                    featureGates:
                      # Bind an imported disk where its VM is scheduled, not wherever the importer
                      # pod happened to land — matters for WaitForFirstConsumer StorageClasses.
                      - HonorWaitForFirstConsumer
                  imagePullPolicy: IfNotPresent
                  infra:
                    nodeSelector:
                      kubernetes.io/os: linux
                  workload:
                    nodeSelector:
                      kubernetes.io/os: linux
                """
        },

        // ── Security ──

        new CatalogEntry
        {
            Key = "kyverno",
            DisplayName = "Kyverno",
            Description = "Kubernetes-native policy engine that enforces admission policies as webhook rules — no new language to learn. Required for Policy Enforcement in the Governance tab. Install on every cluster where you want governance policies applied.",
            Icon = "bi-shield-lock",
            Category = "Security",
            HelmRepoUrl = "https://kyverno.github.io/kyverno/",
            HelmChartName = "kyverno",
            HelmChartVersion = "3.8.1",
            DefaultNamespace = "kyverno",
            DefaultReleaseName = "kyverno",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "replicas", Label = "Replicas",
                    YamlPath = "admissionController.replicas", Type = FormFieldType.Number,
                    DefaultValue = "3",
                    HelpText = "Number of admission controller replicas. The webhook sits in the API server's request path, so a single replica makes every rolling restart, node drain or eviction a window where admission requests fail. 3 is the upstream HA recommendation. Drop to 1 only on throwaway/dev clusters."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "admissionController.container.resources.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "admissionController.container.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                },
                new ComponentFormField
                {
                    Key = "reports-memory-limit", Label = "Reports Controller Memory Limit",
                    YamlPath = "reportsController.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "1Gi", Placeholder = "e.g. 1Gi, 2Gi, 4Gi",
                    HelpText = "Memory ceiling for the reports controller. It caches metadata for every scanned resource, so raise this (2Gi+) on clusters with many namespaces/workloads to avoid OOMKilled crash loops."
                },
                new ComponentFormField
                {
                    Key = "policy-exception-namespace", Label = "PolicyException Namespace",
                    YamlPath = "features.policyExceptions.namespace", Type = FormFieldType.Text,
                    DefaultValue = "kyverno", Placeholder = "e.g. kyverno, *",
                    HelpText = "The one namespace PolicyException resources may live in. Must match the namespace Kyverno is installed into (above) unless you deliberately point it elsewhere. Cannot be empty while exceptions are enabled — the controllers log an error and exceptions end up unscoped, letting any namespace owner except their own workloads from policy. Use \"*\" to allow exceptions in every namespace."
                }
            ],
            DefaultValues = """
                # Admission controller — validates and mutates incoming resources.
                # 3 replicas, the upstream HA recommendation: this webhook is in the API
                # server's request path, so a single replica turns every rolling restart,
                # node drain or eviction into a window where admission calls fail. The
                # chart's pod anti-affinity is "preferred", not "required", so all three
                # still schedule on a single-node cluster; the chart also auto-creates a
                # PodDisruptionBudget (minAvailable: 1) as soon as replicas > 1.
                #
                # Every controller below pins limits.memory explicitly, not only requests.
                # Chart-default limits are not version-stable — 3.8.1 -> 3.9.0 kept the reports
                # controller at a 128Mi default while raising what it actually needs at startup,
                # so overriding requests alone silently left a limit that OOMKills the process
                # during informer cache population.
                admissionController:
                  replicas: 3
                  container:
                    resources:
                      requests:
                        cpu: 100m
                        memory: 256Mi
                      limits:
                        memory: 512Mi

                # Background controller — audits existing resources against policies
                backgroundController:
                  resources:
                    requests:
                      cpu: 50m
                      memory: 128Mi
                    limits:
                      memory: 512Mi

                # Cleanup controller — removes generated resources when a policy is deleted
                cleanupController:
                  resources:
                    requests:
                      cpu: 50m
                      memory: 128Mi
                    limits:
                      memory: 256Mi

                # Reports controller — generates PolicyReport and ClusterPolicyReport objects.
                # Builds PartialObjectMetadata informer caches for every scanned resource kind,
                # so memory scales with cluster object count. A limit is required to keep the
                # kubelet from OOMKilling it right after cache sync on larger clusters; bump the
                # limit further (2Gi+) for clusters with many namespaces/workloads.
                reportsController:
                  resources:
                    requests:
                      cpu: 50m
                      memory: 256Mi
                    limits:
                      memory: 1Gi

                # Enable PolicyException resources so workloads can opt out of specific policies.
                # The namespace is mandatory when the feature is on: the chart renders
                # --exceptionNamespace only when it is set, and every controller logs
                # "--exceptionNamespace cannot be empty" at ERR on start without it. Leaving it
                # empty also leaves exceptions unscoped, so any namespace owner could except
                # their own workloads from policy. Scope them to Kyverno's own namespace, which
                # only cluster operators can write to; set "*" to allow them anywhere.
                features:
                  policyExceptions:
                    enabled: true
                    namespace: kyverno
                """
        },

        new CatalogEntry
        {
            Key = "tetragon",
            DisplayName = "Tetragon (Runtime Security)",
            Description = "eBPF runtime security from the Cilium project: records which process ran in which pod, and with TracingPolicies, file access, network connections and privilege changes, as they happen in the kernel. Kyverno only checks what is admitted; Tetragon watches what then runs. Events are written to the agent's log, so the in-cluster collector ships them to EntKube's logs. Needs a kernel with BTF (5.4+, standard on current distributions); works with or without Cilium as the CNI.",
            Icon = "bi-eye",
            Category = "Security",
            HelmRepoUrl = "https://helm.cilium.io/",
            HelmChartName = "tetragon",
            HelmChartVersion = "1.8.0",
            DefaultNamespace = "tetragon",
            DefaultReleaseName = "tetragon",
            InstallTimeout = "15m0s",
            DetectionCrds = ["tracingpolicies.cilium.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "export-rate-limit", Label = "Event Rate Limit (per node, per minute)",
                    YamlPath = "tetragon.exportRateLimit", Type = FormFieldType.Number,
                    DefaultValue = "1000",
                    HelpText = "Events above this are dropped (and counted) rather than shipped. Every process start in every pod is an event, so an unlimited export can outgrow the telemetry store. -1 removes the limit."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Agent Memory Limit",
                    YamlPath = "tetragon.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "1Gi", Placeholder = "e.g. 1Gi, 2Gi",
                    HelpText = "The agent caches every process on the node; raise this on nodes running thousands of processes."
                },
                new ComponentFormField
                {
                    Key = "service-monitor", Label = "Create ServiceMonitor",
                    YamlPath = "tetragon.prometheus.serviceMonitor.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Lets kube-prometheus-stack scrape event and policy metrics. Needs the Prometheus Operator CRDs."
                }
            ],
            DefaultValues = """
                tetragon:
                  # Process starts, plus whatever TracingPolicies add (kprobes, uprobes, tracepoints, LSM hooks).
                  # Process exits are left out: one per process, and they say little the start did not.
                  exportAllowList: |-
                    {"event_set":["PROCESS_EXEC", "PROCESS_KPROBE", "PROCESS_UPROBE", "PROCESS_TRACEPOINT", "PROCESS_LSM"]}
                  # Health-check probes, the host, the control plane and Tetragon itself are noise.
                  exportDenyList: |-
                    {"health_check":true}
                    {"namespace":["", "cilium", "kube-system", "tetragon"]}
                  # A ceiling per node, so the event stream cannot swamp the telemetry pipeline.
                  exportRateLimit: 1000
                  resources:
                    requests:
                      cpu: 100m
                      memory: 256Mi
                    limits:
                      memory: 1Gi
                  prometheus:
                    serviceMonitor:
                      enabled: false

                export:
                  mode: stdout
                  resources:
                    requests:
                      cpu: 10m
                      memory: 32Mi
                    limits:
                      memory: 128Mi
                """
        },

        // ── Workloads ──

        new CatalogEntry
        {
            Key = "reloader",
            DisplayName = "Reloader",
            Description = "Rolls a Deployment, StatefulSet or DaemonSet when a Secret or ConfigMap it uses changes. Kubernetes does not do this on its own: a pod that reads a secret as an environment variable keeps the old value until it restarts, so a password rotated in the vault and synced to the cluster is not in use until the app is restarted. Workloads opt in with the annotation reloader.stakater.com/auto: \"true\", or every workload at once with the cluster-wide toggle.",
            Icon = "bi-arrow-repeat",
            Category = "Workloads",
            HelmRepoUrl = "https://stakater.github.io/stakater-charts",
            HelmChartName = "reloader",
            HelmChartVersion = "2.2.19",
            DefaultNamespace = "reloader",
            DefaultReleaseName = "reloader",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "auto-reload-all", Label = "Restart every workload on change",
                    YamlPath = "reloader.autoReloadAll", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Off: only workloads annotated reloader.stakater.com/auto: \"true\" are restarted. On: every workload on the cluster restarts when a Secret or ConfigMap it references changes, including other components' pods."
                },
                new ComponentFormField
                {
                    Key = "reload-strategy", Label = "Restart Method",
                    YamlPath = "reloader.reloadStrategy", Type = FormFieldType.Select,
                    Options = ["annotations", "env-vars"],
                    DefaultValue = "annotations",
                    HelpText = "annotations: stamps the pod template's annotations to trigger the rollout. env-vars: adds a variable holding the secret's hash to each container instead."
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "reloader.deployment.resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "reloader.deployment.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "512Mi", Placeholder = "e.g. 512Mi, 1Gi"
                }
            ],
            DefaultValues = """
                reloader:
                  # Only workloads annotated reloader.stakater.com/auto: "true" are restarted.
                  autoReloadAll: false
                  # Trigger rollouts through a pod-template annotation rather than an injected
                  # environment variable, so containers' environments stay as the app defined them.
                  reloadStrategy: annotations
                  readOnlyRootFileSystem: true
                  deployment:
                    resources:
                      requests:
                        cpu: 10m
                        memory: 128Mi
                      limits:
                        memory: 512Mi
                """
        },

        new CatalogEntry
        {
            Key = "descheduler",
            DisplayName = "Descheduler",
            Description = "Moves pods that the scheduler would place differently today: off nodes they no longer tolerate or fit, away from duplicates and topology-spread violations, and from busy nodes onto underused ones after new nodes join. It evicts through the eviction API, so PodDisruptionBudgets are respected; pods with persistent volumes, system-critical pods and pods without a controller are never moved.",
            Icon = "bi-shuffle",
            Category = "Workloads",
            HelmRepoUrl = "https://kubernetes-sigs.github.io/descheduler/",
            HelmChartName = "descheduler",
            HelmChartVersion = "0.37.0",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "descheduler",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "interval", Label = "Run Every",
                    YamlPath = "deschedulingInterval", Type = FormFieldType.Text,
                    DefaultValue = "10m", Placeholder = "e.g. 10m, 30m, 1h",
                    HelpText = "How often the descheduler looks for pods to move. Each pass can restart pods, so shorter is not better."
                },
                new ComponentFormField
                {
                    Key = "dry-run", Label = "Dry Run",
                    YamlPath = "cmdOptions.dry-run", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Log which pods would be evicted without evicting any. Useful to see what it will do on a busy cluster first."
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi, 512Mi"
                }
            ],
            DefaultValues = """
                # A long-running Deployment that wakes every deschedulingInterval. The chart's default is a
                # CronJob every two minutes, which leaves a pod object behind on every run.
                kind: Deployment
                deschedulingInterval: 10m

                cmdOptions:
                  v: 3
                  dry-run: false

                resources:
                  requests:
                    cpu: 50m
                    memory: 128Mi
                  limits:
                    memory: 256Mi

                deschedulerPolicy:
                  profiles:
                    - name: default
                      pluginConfig:
                        - name: DefaultEvictor
                          args:
                            podProtections:
                              # Pods with only emptyDir scratch space may move; pods with a PVC never do.
                              defaultDisabled:
                                - "PodsWithLocalStorage"
                              extraEnabled:
                                - "PodsWithPVC"
                        - name: RemoveDuplicates
                        - name: RemovePodsHavingTooManyRestarts
                          args:
                            podRestartThreshold: 100
                            includingInitContainers: true
                        - name: RemovePodsViolatingNodeAffinity
                          args:
                            nodeAffinityType:
                              - requiredDuringSchedulingIgnoredDuringExecution
                        - name: RemovePodsViolatingNodeTaints
                        - name: RemovePodsViolatingInterPodAntiAffinity
                        - name: RemovePodsViolatingTopologySpreadConstraint
                        # Spreads load from busy nodes onto underused ones. With cluster-autoscaler this
                        # also keeps underused nodes occupied, so they are scaled down less readily; remove
                        # it from the balance list below on clusters where shrinking matters more.
                        - name: LowNodeUtilization
                          args:
                            thresholds:
                              cpu: 20
                              memory: 20
                              pods: 20
                            targetThresholds:
                              cpu: 50
                              memory: 50
                              pods: 50
                      plugins:
                        balance:
                          enabled:
                            - RemoveDuplicates
                            - RemovePodsViolatingTopologySpreadConstraint
                            - LowNodeUtilization
                        deschedule:
                          enabled:
                            - RemovePodsHavingTooManyRestarts
                            - RemovePodsViolatingNodeTaints
                            - RemovePodsViolatingNodeAffinity
                            - RemovePodsViolatingInterPodAntiAffinity
                """
        },

        // ── Autoscaling ──

        new CatalogEntry
        {
            Key = "metrics-server",
            DisplayName = "Metrics Server",
            Description = "Serves the Kubernetes resource metrics API (metrics.k8s.io): live CPU and memory for every pod and node. CPU/memory HorizontalPodAutoscalers and kubectl top do nothing without it. Most managed clusters (AKS, GKE, EKS, k3s, RKE2, Gardener) already run one. When the cluster already serves the metrics API, from any namespace, Install tracks that server instead of installing a second.",
            Icon = "bi-speedometer2",
            Category = "Autoscaling",
            HelmRepoUrl = "https://kubernetes-sigs.github.io/metrics-server/",
            HelmChartName = "metrics-server",
            HelmChartVersion = "3.14.0",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "metrics-server",
            // Read by exact name, so KEDA's v1beta1.external.metrics.k8s.io can never be mistaken for it.
            ProvidedByApiService = "v1beta1.metrics.k8s.io",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "200Mi", Placeholder = "e.g. 200Mi, 300Mi"
                },
                new ComponentFormField
                {
                    Key = "memory-limit", Label = "Memory Limit",
                    YamlPath = "resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "500Mi", Placeholder = "e.g. 500Mi, 1Gi",
                    HelpText = "Memory grows with the number of nodes and pods; raise it on large clusters."
                }
            ],
            DefaultValues = """
                # kind and plain kubeadm clusters serve kubelet metrics with a self-signed certificate,
                # which metrics-server rejects: the pod never turns Ready and the install times out.
                # On those clusters only, uncomment the two lines below. The flag skips verifying the
                # kubelet's certificate; the connection is still encrypted. The lasting fix is
                # serverTLSBootstrap: true in the kubelet configuration, which gets CA-signed certificates.
                # args:
                #   - --kubelet-insecure-tls

                resources:
                  requests:
                    cpu: 100m
                    memory: 200Mi
                  limits:
                    memory: 500Mi
                """
        },

        new CatalogEntry
        {
            Key = "keda",
            DisplayName = "KEDA",
            Description = "Kubernetes Event-Driven Autoscaling. Scales workloads based on event sources (queues, streams, metrics, cron) in addition to CPU/memory — including scale-to-zero. Installs the keda.sh CRDs (ScaledObject, ScaledJob, TriggerAuthentication) and the operator, metrics adapter, and admission webhooks.",
            Icon = "bi-arrows-angle-expand",
            Category = "Autoscaling",
            HelmRepoUrl = "https://kedacore.github.io/charts",
            HelmChartName = "keda",
            HelmChartVersion = "2.20.0",
            DefaultNamespace = "keda",
            DefaultReleaseName = "keda",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-crds", Label = "Install CRDs",
                    YamlPath = "crds.install", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Install the KEDA Custom Resource Definitions (ScaledObject, ScaledJob, TriggerAuthentication) with the chart"
                },
                new ComponentFormField
                {
                    Key = "operator-replicas", Label = "Operator Replicas",
                    YamlPath = "operator.replicaCount", Type = FormFieldType.Number,
                    DefaultValue = "1",
                    HelpText = "Number of KEDA operator replicas. Use 2 for high-availability production clusters (leader election handles failover)."
                },
                new ComponentFormField
                {
                    Key = "cpu-request", Label = "CPU Request",
                    YamlPath = "resources.operator.requests.cpu", Type = FormFieldType.Text,
                    DefaultValue = "100m", Placeholder = "e.g. 100m, 250m"
                },
                new ComponentFormField
                {
                    Key = "memory-request", Label = "Memory Request",
                    YamlPath = "resources.operator.requests.memory", Type = FormFieldType.Text,
                    DefaultValue = "128Mi", Placeholder = "e.g. 128Mi, 256Mi"
                }
            ],
            DefaultValues = """
                # Install the KEDA CRDs with the chart
                crds:
                  install: true

                # KEDA operator — watches ScaledObject/ScaledJob resources
                operator:
                  replicaCount: 1

                # Resource allocation for the core KEDA pods
                resources:
                  operator:
                    requests:
                      cpu: 100m
                      memory: 128Mi
                  metricServer:
                    requests:
                      cpu: 100m
                      memory: 128Mi
                """
        },

        // The self-heal watchdog (src/EntKube.SelfHeal, docs/self-heal.md). It restarts Deployments
        // the Kubernetes deployment controller has stopped acting on — the 2026-11-30 incident, where
        // KEDA asked for replicas after a controller-manager failover and two Deployments sat at zero
        // pods for six hours.
        //
        // ⚠️ The image tag below is the version. scripts/release.sh reads it from here to tag the image
        // it builds, so bumping it is how a new watchdog ships — and ManifestFollowsCatalog is what
        // carries the bump to clusters that already run one.
        new CatalogEntry
        {
            Key = "entkube-selfheal",
            DisplayName = "Self-heal watchdog",
            Description = "Restarts Deployments the Kubernetes deployment controller has stopped acting on — for example after a controller-manager failover, when KEDA has asked for replicas and no pods appear. Watches every Deployment a KEDA ScaledObject scales, plus any labelled entkube.io/self-heal: \"true\" (label a Deployment \"false\" to exclude it). A Deployment stuck for 3 minutes is restarted the way 'kubectl rollout restart' does it, at most once per 15 minutes; if it is still stuck 5 minutes later the watchdog stops and leaves it to the alert. Every restart is an Event on the Deployment and a count in entkube_selfheal_restarts_total.",
            Icon = "bi-bandaid",
            Category = "Workloads",
            ComponentType = "Manifest",
            ManifestFollowsCatalog = true,
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "entkube-system",
            DefaultReleaseName = "entkube-selfheal",
            ImageRegistryHost = "entit.azurecr.io",
            FormFields = [],
            DefaultValues = """
                ---
                apiVersion: v1
                kind: Namespace
                metadata:
                  name: entkube-system
                  labels:
                    app.kubernetes.io/managed-by: entkube
                ---
                apiVersion: v1
                kind: ServiceAccount
                metadata:
                  name: entkube-selfheal
                  namespace: entkube-system
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                ---
                # Everything the watchdog may do, in one place. It reads Deployments and patches them
                # (the restart, and its own marks); it reads KEDA ScaledObjects to learn which
                # Deployments to watch; it writes an Event when it acts. Nothing else.
                apiVersion: rbac.authorization.k8s.io/v1
                kind: ClusterRole
                metadata:
                  name: entkube-selfheal
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                rules:
                  - apiGroups: ["apps"]
                    resources: ["deployments"]
                    verbs: ["get", "list", "patch"]
                  - apiGroups: ["keda.sh"]
                    resources: ["scaledobjects"]
                    verbs: ["list"]
                  - apiGroups: [""]
                    resources: ["events"]
                    verbs: ["create"]
                ---
                apiVersion: rbac.authorization.k8s.io/v1
                kind: ClusterRoleBinding
                metadata:
                  name: entkube-selfheal
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                roleRef:
                  apiGroup: rbac.authorization.k8s.io
                  kind: ClusterRole
                  name: entkube-selfheal
                subjects:
                  - kind: ServiceAccount
                    name: entkube-selfheal
                    namespace: entkube-system
                ---
                # One more thing it may read, and only this one object: the kube-controller-manager's
                # leader lease, to report how often leadership changes hands.
                apiVersion: rbac.authorization.k8s.io/v1
                kind: Role
                metadata:
                  name: entkube-selfheal-leader-lease
                  namespace: kube-system
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                rules:
                  - apiGroups: ["coordination.k8s.io"]
                    resources: ["leases"]
                    resourceNames: ["kube-controller-manager"]
                    verbs: ["get"]
                ---
                apiVersion: rbac.authorization.k8s.io/v1
                kind: RoleBinding
                metadata:
                  name: entkube-selfheal-leader-lease
                  namespace: kube-system
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                roleRef:
                  apiGroup: rbac.authorization.k8s.io
                  kind: Role
                  name: entkube-selfheal-leader-lease
                subjects:
                  - kind: ServiceAccount
                    name: entkube-selfheal
                    namespace: entkube-system
                ---
                apiVersion: apps/v1
                kind: Deployment
                metadata:
                  name: entkube-selfheal
                  namespace: entkube-system
                  labels:
                    app.kubernetes.io/name: entkube-selfheal
                    app.kubernetes.io/managed-by: entkube
                    # The watchdog does not watch itself: restarted by its own hand it would forget
                    # every stopwatch it was keeping.
                    entkube.io/self-heal: "false"
                spec:
                  # Exactly one, and never two side by side during an upgrade: two watchdogs would
                  # each keep their own time and could both restart the same Deployment.
                  replicas: 1
                  strategy:
                    type: Recreate
                  selector:
                    matchLabels:
                      app.kubernetes.io/name: entkube-selfheal
                  template:
                    metadata:
                      labels:
                        app.kubernetes.io/name: entkube-selfheal
                    spec:
                      serviceAccountName: entkube-selfheal
                      imagePullSecrets:
                        - name: entkube-registry
                      securityContext:
                        runAsNonRoot: true
                        runAsUser: 1654
                        runAsGroup: 1654
                        seccompProfile:
                          type: RuntimeDefault
                      containers:
                        - name: watchdog
                          image: entit.azurecr.io/entkube-selfheal:0.1.0
                          ports:
                            - name: metrics
                              containerPort: 8080
                          env:
                            # Nothing is written to disk, and the root filesystem is read-only.
                            - name: DOTNET_EnableDiagnostics
                              value: "0"
                          # A watchdog that has stopped looking reports unhealthy and is restarted.
                          livenessProbe:
                            httpGet:
                              path: /healthz
                              port: metrics
                            initialDelaySeconds: 30
                            periodSeconds: 30
                            failureThreshold: 3
                          resources:
                            requests:
                              cpu: 20m
                              memory: 64Mi
                            limits:
                              memory: 160Mi
                          securityContext:
                            allowPrivilegeEscalation: false
                            readOnlyRootFilesystem: true
                            capabilities:
                              drop: ["ALL"]
                """
        },

        // ── Networking ──

        new CatalogEntry
        {
            Key = "strongswan-gateway",
            DisplayName = "StrongSwan IPsec Gateway",
            Description = "IKEv2/IPsec gateway pod for site-to-site VPN tunnels. Exposes UDP 500/4500 via a LoadBalancer Service. swanctl.conf and the PSK secret are synced from EntKube — use the VPN tunnel's 'Sync Config' action after install.",
            Icon = "bi-shield-lock",
            Category = "Networking",
            ComponentType = "Manifest",
            // No Helm repo — this is a raw manifest applied via kubectl apply.
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "vpn-system",
            DefaultReleaseName = "strongswan",
            // The DefaultValues field holds the initial Kubernetes manifest YAML.
            // Operators can edit this YAML in the component's advanced editor before install.
            // After install, use VPN > Sync Config to push the swanctl.conf + PSK.
            DefaultValues = """
                # StrongSwan IKEv2/IPsec gateway
                # Deployed as a Deployment (not DaemonSet) so it gets exactly one pod
                # and the LoadBalancer Service routes to it.
                # The swanctl.conf and PSK are managed by EntKube via the VPN tunnel's
                # "Sync Config" action, which writes a ConfigMap + Secret into this namespace.
                ---
                apiVersion: v1
                kind: Namespace
                metadata:
                  name: vpn-system
                ---
                apiVersion: v1
                kind: ServiceAccount
                metadata:
                  name: strongswan
                  namespace: vpn-system
                ---
                apiVersion: apps/v1
                kind: Deployment
                metadata:
                  name: strongswan
                  namespace: vpn-system
                  labels:
                    app: strongswan
                spec:
                  replicas: 1
                  selector:
                    matchLabels:
                      app: strongswan
                  template:
                    metadata:
                      labels:
                        app: strongswan
                    spec:
                      serviceAccountName: strongswan
                      containers:
                        - name: strongswan
                          # linux/amd64 only — change tag to match your cluster arch if needed.
                          # Available tags: 6.0.6, 6.0.5, latest (see hub.docker.com/r/strongx509/strongswan)
                          image: strongx509/strongswan:6.0.6
                          imagePullPolicy: IfNotPresent
                          securityContext:
                            capabilities:
                              add:
                                - NET_ADMIN
                                - NET_RAW
                                - SYS_MODULE
                          ports:
                            - name: ike
                              containerPort: 500
                              protocol: UDP
                            - name: nat-t
                              containerPort: 4500
                              protocol: UDP
                          resources:
                            requests:
                              cpu: 100m
                              memory: 64Mi
                            limits:
                              memory: 128Mi
                          volumeMounts:
                            # Both connections and secrets must be in conf.d/ so swanctl --load-all
                            # picks them up. Use subPath mounts to avoid clobbering each other.
                            - name: config
                              mountPath: /etc/swanctl/conf.d/connections.conf
                              subPath: connections.conf
                              readOnly: true
                            - name: secrets
                              mountPath: /etc/swanctl/conf.d/secrets.conf
                              subPath: secrets.conf
                              readOnly: true
                      volumes:
                        - name: config
                          configMap:
                            name: strongswan-config
                            optional: true
                        - name: secrets
                          secret:
                            secretName: strongswan-secrets
                            optional: true
                ---
                apiVersion: v1
                kind: Service
                metadata:
                  name: strongswan
                  namespace: vpn-system
                  annotations:
                    # Remove this annotation if your cloud provider does not support it
                    # service.beta.kubernetes.io/aws-load-balancer-type: nlb
                spec:
                  type: LoadBalancer
                  selector:
                    app: strongswan
                  ports:
                    - name: ike
                      port: 500
                      targetPort: 500
                      protocol: UDP
                    - name: nat-t
                      port: 4500
                      targetPort: 4500
                      protocol: UDP
                """,
            FormFields = []
        },

        new CatalogEntry
        {
            Key = "wg-easy",
            DisplayName = "WireGuard Easy (wg-easy)",
            Description = "WireGuard VPN server with web UI. Reuses the existing Istio external gateway's LoadBalancer (no new LB Service): the gateway exposes UDP 51820 and an EnvoyFilter proxies it to the wg-easy pod, so WireGuard rides the gateway's existing external IP. The web UI is exposed as an HTTPRoute on the same gateway. Requires the Istio External Gateway to expose the WireGuard UDP port (its Helm values include it). All resources are lifecycle-managed.",
            Icon = "bi-shield-check",
            Category = "Networking",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "wg-easy",
            DefaultReleaseName = "wg-easy",
            DefaultValues = """
                ---
                apiVersion: v1
                kind: Namespace
                metadata:
                  name: wg-easy
                ---
                apiVersion: v1
                kind: PersistentVolumeClaim
                metadata:
                  name: wg-easy-config
                  namespace: wg-easy
                spec:
                  accessModes:
                    - ReadWriteOnce
                  resources:
                    requests:
                      storage: 1Gi
                ---
                # Internal ClusterIP — upstream for the gateway's Envoy UDP proxy (51820)
                # and backend for the HTTPRoute web UI (51821).
                apiVersion: v1
                kind: Service
                metadata:
                  name: wg-easy-svc
                  namespace: wg-easy
                spec:
                  type: ClusterIP
                  selector:
                    app: wg-easy
                  ports:
                    - name: wireguard
                      port: 51820
                      targetPort: 51820
                      protocol: UDP
                    - name: web-ui
                      port: 51821
                      targetPort: 51821
                      protocol: TCP
                ---
                apiVersion: apps/v1
                kind: Deployment
                metadata:
                  name: wg-easy
                  namespace: wg-easy
                  labels:
                    app: wg-easy
                spec:
                  replicas: 1
                  selector:
                    matchLabels:
                      app: wg-easy
                  strategy:
                    type: Recreate
                  template:
                    metadata:
                      labels:
                        app: wg-easy
                    spec:
                      containers:
                        - name: wg-easy
                          image: ghcr.io/wg-easy/wg-easy:14
                          imagePullPolicy: IfNotPresent
                          securityContext:
                            privileged: true
                          ports:
                            - name: wireguard
                              containerPort: 51820
                              protocol: UDP
                            - name: web-ui
                              containerPort: 51821
                              protocol: TCP
                          # WG_HOST and PASSWORD_HASH come from the wg-easy-env K8s Secret
                          # (created by EntKube vault sync — set the FormFields before installing).
                          envFrom:
                            - secretRef:
                                name: wg-easy-env
                          env:
                            - name: LANG
                              value: en
                            - name: WG_PRE_UP
                              value: "sysctl -w net.ipv4.ip_forward=1"
                            - name: WG_PORT
                              value: "51820"
                            - name: WG_DEFAULT_ADDRESS
                              value: "10.8.0.x"
                            - name: WG_DEFAULT_DNS
                              value: "%%WG_DNS%%"
                            - name: WG_ALLOWED_IPS
                              value: "%%WG_ALLOWED_IPS%%"
                            - name: WG_MTU
                              value: "1480"
                          volumeMounts:
                            - name: config
                              mountPath: /etc/wireguard
                            - name: modules
                              mountPath: /lib/modules
                              readOnly: true
                          resources:
                            requests:
                              cpu: 100m
                              memory: 64Mi
                            limits:
                              memory: 256Mi
                      volumes:
                        - name: config
                          persistentVolumeClaim:
                            claimName: wg-easy-config
                        - name: modules
                          hostPath:
                            path: /lib/modules
                      restartPolicy: Always
                      terminationGracePeriodSeconds: 30
                ---
                # EnvoyFilter: makes the existing Istio gateway forward WireGuard UDP 51820
                # to the wg-easy pod, reusing the gateway's LoadBalancer IP (no new LB
                # Service). The gateway's LoadBalancer must already expose UDP 51820 — the
                # Istio External Gateway component adds that port to its Helm values.
                #
                # %%WG_GATEWAY%% is substituted at apply-time with the gateway's release
                # name (e.g. istio-ingress-external), which is also the gateway pods' 'app'
                # label, so the workloadSelector targets exactly those pods.
                #
                # Two patches are required:
                #   1. CLUSTER — Istio does NOT auto-generate an outbound cluster for a UDP
                #      service port, so we define one explicitly (STRICT_DNS to wg-easy-svc).
                #      The previous version pointed at outbound|51820|... which never existed,
                #      which is why no UDP ever reached the pod.
                #   2. LISTENER — a UDP listener on 0.0.0.0:51820 whose udp_proxy filter
                #      forwards to the explicit cluster above.
                apiVersion: networking.istio.io/v1alpha3
                kind: EnvoyFilter
                metadata:
                  name: wg-easy-udp-proxy
                  namespace: istio-system
                spec:
                  workloadSelector:
                    labels:
                      app: %%WG_GATEWAY%%
                  configPatches:
                    - applyTo: CLUSTER
                      match:
                        context: GATEWAY
                      patch:
                        operation: ADD
                        value:
                          name: wg_easy_udp_cluster
                          connect_timeout: 5s
                          type: STRICT_DNS
                          lb_policy: ROUND_ROBIN
                          load_assignment:
                            cluster_name: wg_easy_udp_cluster
                            endpoints:
                              - lb_endpoints:
                                  - endpoint:
                                      address:
                                        socket_address:
                                          protocol: UDP
                                          address: wg-easy-svc.wg-easy.svc.cluster.local
                                          port_value: 51820
                    - applyTo: LISTENER
                      match:
                        context: GATEWAY
                      patch:
                        operation: ADD
                        value:
                          name: wg_easy_udp_51820
                          address:
                            socket_address:
                              protocol: UDP
                              address: 0.0.0.0
                              port_value: 51820
                          udp_listener_config:
                            downstream_socket_config: {}
                          listener_filters:
                            - name: envoy.filters.udp_listener.udp_proxy
                              typed_config:
                                "@type": type.googleapis.com/envoy.extensions.filters.udp.udp_proxy.v3.UdpProxyConfig
                                stat_prefix: wg_easy_wireguard
                                # 'matcher' (not the deprecated 'cluster' field) — this
                                # solution installs the latest Istio/Envoy, where udp_proxy
                                # routing is matcher-based. on_no_match routes all packets
                                # to the explicit cluster defined above.
                                matcher:
                                  on_no_match:
                                    action:
                                      name: route
                                      typed_config:
                                        "@type": type.googleapis.com/envoy.extensions.filters.udp.udp_proxy.v3.Route
                                        cluster: wg_easy_udp_cluster
                                idle_timeout: 120s

                # The web UI is NOT exposed by a hand-written HTTPRoute here. It used to be, and
                # that route could only ever serve plaintext: a route in the component manifest is
                # invisible to the Gateway generator, so no HTTPS listener and no certificate were
                # ever created for the hostname, and the route attached to the port-80 listener —
                # the WireGuard admin UI, password field and all, over cleartext HTTP.
                #
                # The UI is registered as a normal ExternalRoute instead (see
                # CatalogComponentRegistrar.SaveWgEasyConfigIfNeededAsync), which gets it the same
                # HTTPS listener, cert-manager Certificate, HSTS header and listener pinning as
                # every other exposed service.
                """,
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "wg-gateway",
                    Label = "Istio Gateway",
                    YamlPath = "",
                    Type = FormFieldType.GatewaySelector,
                    StoreAsSecret = true,
                    SecretName = "WG_GATEWAY_NAME",
                    ManifestPlaceholder = "%%WG_GATEWAY%%",
                    HelpText = "Which Istio gateway to route WireGuard through. Selecting one auto-detects its LoadBalancer IP and fills in the hostname below."
                },
                new ComponentFormField
                {
                    Key = "wg-host",
                    Label = "Public Hostname / IP",
                    YamlPath = "",
                    Type = FormFieldType.Text,
                    StoreAsSecret = true,
                    SecretName = "WG_HOST",
                    KubernetesSecretName = "wg-easy-env",
                    KubernetesSecretNamespace = "wg-easy",
                    ManifestPlaceholder = "%%WG_HOST%%",
                    Placeholder = "vpn.example.com",
                    HelpText = "The public address WireGuard clients connect to, and the web-UI hostname. Enter a DNS hostname (recommended) that resolves to the selected gateway's LoadBalancer IP — the gateway IP is auto-filled only as a starting point, but a hostname is preferred so clients aren't pinned to a literal IP. It's substituted into the web-UI HTTPRoute automatically."
                },
                new ComponentFormField
                {
                    Key = "admin-password",
                    Label = "Admin Password",
                    YamlPath = "",
                    Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    SecretName = "PASSWORD_HASH",
                    KubernetesSecretName = "wg-easy-env",
                    KubernetesSecretNamespace = "wg-easy",
                    BcryptOnSync = true,
                    HelpText = "Plain-text password stored in vault. EntKube automatically bcrypt-hashes it (cost 12) when syncing to the wg-easy-env K8s Secret as PASSWORD_HASH."
                },
                new ComponentFormField
                {
                    Key = "wg-allowed-ips",
                    Label = "Allowed IPs (cluster CIDRs)",
                    YamlPath = "",
                    Type = FormFieldType.Text,
                    StoreAsSecret = true,
                    SecretName = "WG_ALLOWED_IPS",
                    ManifestPlaceholder = "%%WG_ALLOWED_IPS%%",
                    DefaultValue = "100.96.0.0/11,10.250.0.0/16,100.64.0.0/13",
                    Placeholder = "100.96.0.0/11,10.250.0.0/16,100.64.0.0/13",
                    HelpText = "Comma-separated CIDRs that VPN clients route through the tunnel — must cover your cluster's Pod, Service, and node networks. The Service CIDR (where Cluster DNS lives) MUST be included or in-cluster name resolution fails over the VPN."
                },
                new ComponentFormField
                {
                    Key = "wg-dns",
                    Label = "Cluster DNS (CoreDNS ClusterIP)",
                    YamlPath = "",
                    Type = FormFieldType.Text,
                    StoreAsSecret = true,
                    SecretName = "WG_DNS",
                    ManifestPlaceholder = "%%WG_DNS%%",
                    DefaultValue = "100.64.0.10",
                    Placeholder = "100.64.0.10",
                    HelpText = "The in-cluster DNS (CoreDNS/kube-dns) Service ClusterIP, so VPN clients can resolve *.svc.cluster.local. Usually the .10 address of your Service CIDR (e.g. 100.64.0.10). Its CIDR must also appear in Allowed IPs above."
                }
            ]
        },

        new CatalogEntry
        {
            Key = "tailscale-operator",
            DisplayName = "Tailscale Operator",
            Description = "The official Tailscale Kubernetes Operator. Exposes Kubernetes services and Ingresses directly into your Tailscale network — no manual WireGuard config, no self-hosted coordination server. ACLs and access policies are managed in the Tailscale admin console. Supports both L3 (per-service proxy pods) and L7 (Ingress with HTTPS).",
            Icon = "bi-shield-lock",
            Category = "Networking",
            HelmRepoUrl = "https://pkgs.tailscale.com/helmcharts",
            HelmChartName = "tailscale-operator",
            HelmChartVersion = "1.82.0",
            DefaultNamespace = "tailscale",
            DefaultReleaseName = "tailscale-operator",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "oauth-client-id",
                    Label = "OAuth Client ID",
                    YamlPath = "oauth.clientId",
                    Type = FormFieldType.Text,
                    Placeholder = "kXXXXXXXXXXXXX",
                    HelpText = "Create an OAuth client in the Tailscale admin console (Settings → OAuth clients) with 'Devices: Read/Write' and 'Routes: Read/Write' scopes. Tag it with the same tag you put in defaultTags below."
                },
                new ComponentFormField
                {
                    Key = "oauth-client-secret",
                    Label = "OAuth Client Secret",
                    YamlPath = "oauth.clientSecret",
                    Type = FormFieldType.Password,
                    Placeholder = "tskey-client-...",
                    HelpText = "The secret key shown once when you create the OAuth client."
                },
                new ComponentFormField
                {
                    Key = "operator-hostname",
                    Label = "Operator hostname",
                    YamlPath = "operatorConfig.hostname",
                    Type = FormFieldType.Text,
                    DefaultValue = "k8s-operator",
                    Placeholder = "k8s-operator",
                    HelpText = "Device name the operator registers itself under in your tailnet."
                },
                new ComponentFormField
                {
                    Key = "default-tags",
                    Label = "Default device tags",
                    YamlPath = "operatorConfig.defaultTags",
                    Type = FormFieldType.Text,
                    DefaultValue = "tag:k8s",
                    Placeholder = "tag:k8s",
                    HelpText = "Comma-separated Tailscale ACL tags applied to every proxy device. The OAuth client must have permission to apply these tags."
                },
                new ComponentFormField
                {
                    Key = "cpu-request",
                    Label = "CPU Request",
                    YamlPath = "resources.requests.cpu",
                    Type = FormFieldType.Text,
                    DefaultValue = "100m"
                },
                new ComponentFormField
                {
                    Key = "memory-request",
                    Label = "Memory Request",
                    YamlPath = "resources.requests.memory",
                    Type = FormFieldType.Text,
                    DefaultValue = "128Mi"
                }
            ],
            DefaultValues = """
                oauth:
                  clientId: ""
                  clientSecret: ""

                operatorConfig:
                  hostname: "k8s-operator"
                  defaultTags:
                    - "tag:k8s"

                resources:
                  requests:
                    cpu: 100m
                    memory: 128Mi
                  limits:
                    memory: 256Mi
                """
        },

        new CatalogEntry
        {
            Key = "headscale",
            DisplayName = "Headscale (VPN coordinator)",
            Description = "Self-hosted Tailscale control plane. Runs the coordination server that nodes register against. Once installed, create a subnet router to advertise the cluster service CIDR into your VPN — so Tailscale clients can reach in-cluster services without a per-service tunnel.",
            Icon = "bi-shield-lock-fill",
            Category = "Networking",
            ComponentType = "Manifest",
            HelmRepoUrl = "",
            HelmChartName = "",
            DefaultNamespace = "headscale",
            DefaultReleaseName = "headscale",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "server-url",
                    Label = "Public server URL",
                    YamlPath = "headscale:server-url",
                    Type = FormFieldType.Text,
                    Placeholder = "https://headscale.example.com",
                    StoreAsSecret = true,
                    ManifestPlaceholder = "%%SERVER_URL%%",
                    HelpText = "The public HTTPS URL where headscale is reachable. Must match the hostname you expose via an external route — headscale uses this in coordination messages and magic-DNS records."
                },
                new ComponentFormField
                {
                    Key = "base-domain",
                    Label = "Magic DNS base domain",
                    YamlPath = "headscale:base-domain",
                    Type = FormFieldType.Text,
                    Placeholder = "ts.example.com",
                    DefaultValue = "ts.internal",
                    StoreAsSecret = true,
                    ManifestPlaceholder = "%%BASE_DOMAIN%%",
                    HelpText = "Suffix for Magic DNS hostnames assigned to nodes. Nodes become reachable as <machine>.<user>.<base-domain> within the VPN."
                },
                new ComponentFormField
                {
                    Key = "cluster-issuer",
                    Label = "TLS cluster issuer",
                    YamlPath = "headscale:cluster-issuer",
                    Type = FormFieldType.ClusterIssuer,
                    StoreAsSecret = true,
                    HelpText = "cert-manager ClusterIssuer used to issue the TLS certificate for the public server URL."
                },
                new ComponentFormField
                {
                    Key = "api-key",
                    Label = "API key",
                    YamlPath = "headscale:api-key",
                    Type = FormFieldType.Password,
                    StoreAsSecret = true,
                    HelpText = "Generated after first install by clicking 'Generate API Key' in the VPN tab. Leave blank for initial install."
                }
            ],
            DefaultValues = """
                apiVersion: v1
                kind: Namespace
                metadata:
                  name: headscale
                  labels:
                    app.kubernetes.io/managed-by: entkube
                ---
                apiVersion: v1
                kind: PersistentVolumeClaim
                metadata:
                  name: headscale-data
                  namespace: headscale
                spec:
                  accessModes: [ReadWriteOnce]
                  resources:
                    requests:
                      storage: 2Gi
                ---
                apiVersion: v1
                kind: ConfigMap
                metadata:
                  name: headscale-config
                  namespace: headscale
                data:
                  config.yaml: |
                    server_url: %%SERVER_URL%%
                    listen_addr: 0.0.0.0:8080
                    grpc_listen_addr: 127.0.0.1:50443
                    metrics_listen_addr: 0.0.0.0:9090
                    noise:
                      private_key_path: /var/lib/headscale/noise_private.key
                    prefixes:
                      v4: 100.64.0.0/10
                      v6: fd7a:115c:a1e0::/48
                      allocation: sequential
                    derp:
                      server:
                        enabled: false
                        region_id: 999
                        region_code: "headscale"
                        region_name: "Headscale Embedded DERP"
                        stun_listen_addr: "0.0.0.0:3478"
                      urls:
                        - https://controlplane.tailscale.com/derpmap/default
                      paths: []
                      auto_update_enabled: true
                      update_frequency: 24h
                    database:
                      type: sqlite
                      sqlite:
                        path: /var/lib/headscale/db.sqlite
                        write_ahead_log: true
                    policy:
                      mode: database
                    dns:
                      magic_dns: true
                      base_domain: %%BASE_DOMAIN%%
                      nameservers:
                        global:
                          - 1.1.1.1
                          - 1.0.0.1
                    log:
                      level: info
                ---
                apiVersion: v1
                kind: ConfigMap
                metadata:
                  name: headscale-policy
                  namespace: headscale
                data:
                  policy.hujson: |
                    {
                      "groups": {
                        "group:infra": [],
                        "group:admin": []
                      },
                      "acls": [
                        {"action": "accept", "src": ["*"], "dst": ["*:*"]}
                      ]
                    }
                ---
                apiVersion: apps/v1
                kind: Deployment
                metadata:
                  name: headscale
                  namespace: headscale
                  labels:
                    app: headscale
                    app.kubernetes.io/managed-by: entkube
                spec:
                  replicas: 1
                  selector:
                    matchLabels:
                      app: headscale
                  template:
                    metadata:
                      labels:
                        app: headscale
                    spec:
                      securityContext:
                        fsGroup: 999
                      containers:
                      - name: headscale
                        image: ghcr.io/juanfont/headscale:0.23.0
                        args: ["serve"]
                        ports:
                        - name: http
                          containerPort: 8080
                        - name: metrics
                          containerPort: 9090
                        volumeMounts:
                        - name: data
                          mountPath: /var/lib/headscale
                        - name: config
                          mountPath: /etc/headscale/config.yaml
                          subPath: config.yaml
                        - name: policy
                          mountPath: /etc/headscale/policy.hujson
                          subPath: policy.hujson
                        livenessProbe:
                          httpGet:
                            path: /health
                            port: 8080
                          initialDelaySeconds: 15
                          periodSeconds: 30
                        resources:
                          requests:
                            cpu: 100m
                            memory: 128Mi
                          limits:
                            memory: 256Mi
                      volumes:
                      - name: data
                        persistentVolumeClaim:
                          claimName: headscale-data
                      - name: config
                        configMap:
                          name: headscale-config
                      - name: policy
                        configMap:
                          name: headscale-policy
                ---
                apiVersion: v1
                kind: Service
                metadata:
                  name: headscale
                  namespace: headscale
                  labels:
                    app: headscale
                    app.kubernetes.io/managed-by: entkube
                spec:
                  selector:
                    app: headscale
                  ports:
                  - name: http
                    port: 80
                    targetPort: 8080
                  - name: grpc
                    port: 50443
                    targetPort: 50443
                """
        },

        new CatalogEntry
        {
            Key = "submariner-broker",
            DisplayName = "Submariner Broker",
            Description = "Coordination hub for the Submariner cluster mesh. Stores cluster and endpoint metadata so gateway pods can discover each other. Install on exactly one cluster per mesh — this cluster does not carry data-plane traffic.",
            Icon = "bi-diagram-3",
            Category = "Networking",
            HelmRepoUrl = "https://submariner-io.github.io/submariner-charts/charts",
            HelmChartName = "submariner-k8s-broker",
            HelmChartVersion = "0.17.0",
            DefaultNamespace = "submariner-k8s-broker",
            DefaultReleaseName = "submariner-broker",
            DefaultValues = "",
            FormFields = []
        },

        new CatalogEntry
        {
            Key = "submariner-gateway",
            DisplayName = "Submariner Gateway",
            Description = "IPsec data-plane gateway for the Submariner cluster mesh. Install on every cluster that joins the mesh (including the broker host). Handles encrypted pod-to-pod and service-to-service traffic between clusters via Libreswan.",
            Icon = "bi-hdd-network",
            Category = "Networking",
            HelmRepoUrl = "https://submariner-io.github.io/submariner-charts/charts",
            HelmChartName = "submariner-operator",
            HelmChartVersion = "0.17.0",
            DefaultNamespace = "submariner-operator",
            DefaultReleaseName = "submariner",
            DefaultValues = """
                submariner:
                  cableDriver: libreswan
                """,
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "broker-api-server",
                    Label = "Broker API Server URL",
                    YamlPath = "broker.server",
                    Type = FormFieldType.Text,
                    Placeholder = "https://<broker-cluster-api>:6443"
                },
                new ComponentFormField
                {
                    Key = "broker-token",
                    Label = "Broker Token",
                    YamlPath = "broker.token",
                    Type = FormFieldType.Password,
                    StoreAsSecret = true
                },
                new ComponentFormField
                {
                    Key = "cluster-cidr",
                    Label = "Pod CIDR",
                    YamlPath = "submariner.clusterCidr",
                    Type = FormFieldType.Text,
                    Placeholder = "e.g. 10.244.0.0/16"
                },
                new ComponentFormField
                {
                    Key = "service-cidr",
                    Label = "Service CIDR",
                    YamlPath = "submariner.serviceCidr",
                    Type = FormFieldType.Text,
                    Placeholder = "e.g. 10.96.0.0/12"
                },
                new ComponentFormField
                {
                    Key = "cable-driver",
                    Label = "Cable Driver",
                    YamlPath = "submariner.cableDriver",
                    Type = FormFieldType.Select,
                    DefaultValue = "libreswan",
                    Options = ["libreswan", "wireguard"]
                }
            ]
        },

        // ── Own machines ──
        // What a cloud hands a cluster and a rack of machines does not: addresses for
        // LoadBalancer Services, and somewhere to put volumes. Without the first, an ingress
        // gateway's Service stays "pending" for ever; without the second, nothing that claims a
        // volume starts. The bare-metal baseline installs MetalLB with a pool and one of the two
        // volume providers (see BareMetalBaseline).

        new CatalogEntry
        {
            Key = "metallb",
            DisplayName = "MetalLB",
            Description = "Gives LoadBalancer Services an address on clusters that run on your own machines, where no cloud hands one out. Announces each address on the local network (layer 2): one machine answers for it and another takes over if that machine goes away. Does nothing until it has an address pool; install \"MetalLB address pool\" next. Not for clusters on a cloud, which bring their own load balancers.",
            Icon = "bi-signpost-split",
            Category = "Networking",
            HelmRepoUrl = "https://metallb.github.io/metallb",
            HelmChartName = "metallb",
            HelmChartVersion = "0.16.2",
            DefaultNamespace = "metallb-system",
            DefaultReleaseName = "metallb",
            // The speaker runs on the host network of every machine, with NET_RAW to answer ARP.
            PodSecurity = "privileged",
            DetectionCrds = ["ipaddresspools.metallb.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "announce-from-control-planes", Label = "Announce from control-plane machines",
                    YamlPath = "speaker.ignoreExcludeLB", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Control-plane machines are normally kept out of load balancing. Turn this on for a cluster with no worker machines, or no machine will answer for the addresses."
                },
                new ComponentFormField
                {
                    Key = "speaker-memory-limit", Label = "Speaker Memory Limit",
                    YamlPath = "speaker.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi"
                },
                new ComponentFormField
                {
                    Key = "controller-memory-limit", Label = "Controller Memory Limit",
                    YamlPath = "controller.resources.limits.memory", Type = FormFieldType.Text,
                    DefaultValue = "256Mi", Placeholder = "e.g. 256Mi"
                }
            ],
            DefaultValues = """
                # Layer 2 only. The chart's default also deploys a routing daemon (frr-k8s) on
                # every machine for BGP; nothing here configures one, so it is left out.
                frrk8s:
                  enabled: false

                controller:
                  resources:
                    requests:
                      cpu: 25m
                      memory: 64Mi
                    limits:
                      memory: 256Mi

                speaker:
                  frr:
                    enabled: false
                  # false: machines labelled node.kubernetes.io/exclude-from-external-load-balancers
                  # (control planes) do not answer for addresses.
                  ignoreExcludeLB: false
                  resources:
                    requests:
                      cpu: 25m
                      memory: 64Mi
                    limits:
                      memory: 256Mi
                """
        },

        new CatalogEntry
        {
            Key = "metallb-address-pool",
            DisplayName = "MetalLB address pool",
            Description = "The addresses MetalLB may hand to LoadBalancer Services, and the instruction to announce them on the local network. Give it a range that is on the machines' own network, outside the DHCP range, and used by nothing else. Until a range is entered, no Service gets an address.",
            Icon = "bi-list-ol",
            Category = "Networking",
            HelmRepoUrl = "https://metallb.github.io/metallb",
            HelmChartName = "metallb-address-pool",
            DefaultNamespace = "metallb-system",
            DefaultReleaseName = "metallb-address-pool",
            Dependencies = ["metallb"],
            ComponentType = "Manifest",
            // The CRD arrives with MetalLB. Only a pool that exists means this was applied.
            DetectionResource = new DetectionResource("metallb.io", "v1beta1", "ipaddresspools"),
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "addresses", Label = "Address range",
                    YamlPath = "items.0.spec.addresses.0", Type = FormFieldType.Text,
                    Placeholder = "192.168.10.240-192.168.10.250 or 192.168.10.240/28",
                    HelpText = "A range (first-last) or a CIDR block. More ranges can be added under Advanced."
                },
                new ComponentFormField
                {
                    Key = "auto-assign", Label = "Hand out addresses automatically",
                    YamlPath = "items.0.spec.autoAssign", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Off: only a Service that asks for this pool by name gets an address from it."
                }
            ],
            // One document holding both objects: a pool nothing announces hands out addresses
            // nobody can reach. MetalLB reads these only from its own namespace.
            DefaultValues = """
                apiVersion: v1
                kind: List
                items:
                  - apiVersion: metallb.io/v1beta1
                    kind: IPAddressPool
                    metadata:
                      name: entkube-default
                      namespace: metallb-system
                    spec:
                      addresses: []
                      autoAssign: true
                      # Never hand out .0 or .255; some home and office equipment drops them.
                      avoidBuggyIPs: true
                  - apiVersion: metallb.io/v1beta1
                    kind: L2Advertisement
                    metadata:
                      name: entkube-default
                      namespace: metallb-system
                    spec:
                      ipAddressPools:
                        - entkube-default
                """
        },

        new CatalogEntry
        {
            Key = "local-path-provisioner",
            DisplayName = "Local volumes (local-path)",
            Description = "Volumes kept in a directory on the machine a pod runs on, created on demand, and made the cluster's default storage class. Needs nothing from the machines. A volume lives on one machine only: the pod can never move to another, and the data is gone if that machine's disk is. Right for a first cluster, for caches, and for databases that replicate themselves across machines (CloudNativePG, Redis); use Longhorn where a volume must survive a machine.",
            Icon = "bi-hdd",
            Category = "Storage",
            ComponentType = "ManifestUrl",
            HelmRepoUrl = "https://raw.githubusercontent.com/rancher/local-path-provisioner/v0.0.38/deploy/local-path-storage.yaml",
            HelmChartName = "",
            DefaultNamespace = "local-path-storage",
            DefaultReleaseName = "local-path-provisioner",
            // Detected by its storage class rather than a CRD, of which it has none. k3s ships this
            // same provisioner, and is rightly reported as already having it.
            DetectionResource = new DetectionResource(
                "storage.k8s.io", "v1", "storageclasses", Matches: "rancher.io/local-path"),
            ManifestPatches =
            [
                new ManifestPatch("", "v1", "Namespace", "local-path-storage",
                    """
                    - op: add
                      path: /metadata/labels
                      value:
                        pod-security.kubernetes.io/enforce: privileged
                    """,
                    "its helper pods mount a host directory, which a baseline namespace refuses"),
                new ManifestPatch("", "v1", "ConfigMap", "local-path-config",
                    """
                    - op: replace
                      path: /data/config.json
                      value: |-
                        {
                                "nodePathMap":[
                                {
                                        "node":"DEFAULT_PATH_FOR_NON_LISTED_NODES",
                                        "paths":["/var/local-path-provisioner"]
                                }
                                ]
                        }
                    """,
                    "volumes go under /var; the released /opt is read-only on Talos"),
                new ManifestPatch("storage.k8s.io", "v1", "StorageClass", "local-path",
                    """
                    - op: add
                      path: /metadata/annotations
                      value:
                        storageclass.kubernetes.io/is-default-class: "true"
                    """,
                    "a claim that names no class needs a default one")
            ],
            FormFields = [],
            DefaultValues = ""
        },

        new CatalogEntry
        {
            Key = "longhorn",
            DisplayName = "Longhorn",
            Description = "Replicated block volumes on the machines' own disks: each volume is kept on several machines, so a pod can move and a machine can be lost. Every machine must have iSCSI before this is installed: the open-iscsi package on a general-purpose Linux, the iscsi-tools and util-linux-tools system extensions in the Talos image. Without it the install succeeds and every volume fails to attach. Becomes the default storage class; do not install next to another default.",
            Icon = "bi-hdd-rack",
            Category = "Storage",
            HelmRepoUrl = "https://charts.longhorn.io",
            HelmChartName = "longhorn",
            HelmChartVersion = "1.12.2",
            DefaultNamespace = "longhorn-system",
            DefaultReleaseName = "longhorn",
            InstallTimeout = "20m0s",
            // Its manager and engines mount host paths and devices.
            PodSecurity = "privileged",
            DetectionCrds = ["volumes.longhorn.io"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "replica-count", Label = "Copies of each volume",
                    YamlPath = "persistence.defaultClassReplicaCount", Type = FormFieldType.Select,
                    DefaultValue = "3", Options = ["1", "2", "3"],
                    HelpText = "Each copy is kept on a different machine. With fewer machines than copies, volumes work but report as degraded."
                },
                new ComponentFormField
                {
                    Key = "default-class", Label = "Default storage class",
                    YamlPath = "persistence.defaultClass", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Turn off when another storage class is already the default."
                },
                new ComponentFormField
                {
                    Key = "data-path", Label = "Data directory on each machine",
                    YamlPath = "defaultSettings.defaultDataPath", Type = FormFieldType.Text,
                    DefaultValue = "/var/lib/longhorn",
                    HelpText = "Where replicas are stored. On Talos this directory must also be mounted into the kubelet."
                }
            ],
            DefaultValues = """
                persistence:
                  defaultClass: true
                  defaultClassReplicaCount: 3
                  reclaimPolicy: Delete

                defaultSettings:
                  defaultDataPath: /var/lib/longhorn

                # The management page. One copy is enough; it is not in the data path.
                longhornUI:
                  replicas: 1
                """
        },

        // ── OpenStack platform (for EntKube-provisioned clusters) ──
        // These make a freshly-provisioned OpenStack cluster fully functional: a CNI so
        // nodes go Ready, the cloud-controller-manager for node lifecycle + Octavia
        // LoadBalancers, and the Cinder CSI driver for dynamic PVCs. CCM + Cinder CSI read
        // an in-cluster "cloud-config" Secret (cloud.conf) that ClusterProvisioningService
        // writes into kube-system from the OpenStack application credential it mints, so no
        // credential fields are needed here.

        new CatalogEntry
        {
            Key = "cilium",
            DisplayName = "Cilium (CNI)",
            Description = "eBPF-based CNI providing pod networking, network policy, and load balancing. The default container network for EntKube-provisioned clusters; installable standalone on any cluster that has no CNI yet.",
            Icon = "bi-bezier2",
            Category = "Networking",
            HelmRepoUrl = "https://helm.cilium.io/",
            HelmChartName = "cilium",
            HelmChartVersion = "1.16.5",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "cilium",
            InstallTimeout = "15m0s",
            DetectionCrds = ["ciliumnetworkpolicies.cilium.io"],
            DefaultValues = """
                ipam:
                  mode: kubernetes
                """,
            FormFields = []
        },

        new CatalogEntry
        {
            Key = "openstack-ccm",
            DisplayName = "OpenStack Cloud Controller Manager",
            Description = "External cloud-controller-manager for OpenStack: initializes nodes, wires Service type=LoadBalancer to Octavia, and manages node lifecycle. Reads the in-cluster 'cloud-config' Secret written during provisioning.",
            Icon = "bi-hdd-network",
            Category = "Networking",
            HelmRepoUrl = "https://kubernetes.github.io/cloud-provider-openstack",
            HelmChartName = "openstack-cloud-controller-manager",
            HelmChartVersion = "2.31.1",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "openstack-ccm",
            InstallTimeout = "15m0s",
            DetectionResource = new DetectionResource("apps", "v1", "daemonsets", "openstack-cloud-controller-manager"),
            DefaultValues = """
                # Reference the cloud-config Secret created by EntKube provisioning
                # (do not let the chart create/overwrite it).
                secret:
                  enabled: true
                  create: false
                  name: cloud-config
                # Run on control-plane nodes before the CNI/other add-ons are up.
                tolerations:
                  - key: node.cloudprovider.kubernetes.io/uninitialized
                    value: "true"
                    effect: NoSchedule
                  - key: node-role.kubernetes.io/control-plane
                    effect: NoSchedule
                  - key: node-role.kubernetes.io/master
                    effect: NoSchedule
                """,
            FormFields = []
        },

        new CatalogEntry
        {
            Key = "openstack-cinder-csi",
            DisplayName = "OpenStack Cinder CSI",
            Description = "CSI driver backing dynamic PersistentVolumeClaims with OpenStack Cinder block volumes. Installs a default StorageClass so ordinary RWO PVCs just work. Reads the in-cluster 'cloud-config' Secret written during provisioning.",
            Icon = "bi-hdd-stack",
            Category = "Storage",
            HelmRepoUrl = "https://kubernetes.github.io/cloud-provider-openstack",
            HelmChartName = "openstack-cinder-csi",
            HelmChartVersion = "2.31.1",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "cinder-csi",
            InstallTimeout = "15m0s",
            Dependencies = ["openstack-ccm"],
            // Detected by the CSIDriver object the chart creates. It used to be detected by the
            // volumesnapshotclasses CRD, which belongs to the snapshot controller (and ships with EKS,
            // GKE and AKS), so any cluster with snapshot support reported Cinder CSI as installed.
            DetectionResource = new DetectionResource(
                "storage.k8s.io", "v1", "csidrivers", "\"cinder.csi.openstack.org\""),
            DefaultValues = """
                secret:
                  enabled: true
                  create: false
                  name: cloud-config
                storageClass:
                  enabled: true
                  delete:
                    isDefault: true
                    allowVolumeExpansion: true
                  retain:
                    isDefault: false
                    allowVolumeExpansion: true
                """,
            FormFields = []
        },

        new CatalogEntry
        {
            Key = "cubefs",
            DisplayName = "CubeFS",
            Description = "Cloud-native distributed storage providing an S3-compatible object gateway (buckets) and shared/RWX filesystem volumes. Layered on the Cinder block StorageClass, it gives a single portable S3 story on any OpenStack — independent of whether the cloud exposes Ceph RGW or Swift. Note: this is a distributed system you operate (master/meta/data nodes); size and tune per environment.",
            Icon = "bi-hdd-stack-fill",
            Category = "Storage",
            HelmRepoUrl = "https://cubefs.github.io/cubefs-helm",
            HelmChartName = "cubefs",
            HelmChartVersion = "3.5.0",
            DefaultNamespace = "cubefs-system",
            DefaultReleaseName = "cubefs",
            InstallTimeout = "20m0s",
            Dependencies = ["openstack-cinder-csi"],
            DetectionCrds = ["cubefsclusters.cubefs.io"],
            DefaultValues = """
                # CubeFS component toggles. Data/meta nodes are backed by the default
                # (Cinder) StorageClass; tune replica counts, disk paths and capacity per
                # environment before production use.
                component:
                  master: true
                  metanode: true
                  datanode: true
                  objectnode: true   # the S3 gateway EntKube storage links consume
                  client: false
                  csi: true
                """,
            FormFields = []
        },

        // ── Autoscaling ──

        new CatalogEntry
        {
            Key = "cluster-autoscaler",
            DisplayName = "Cluster Autoscaler (Nodes)",
            Description = "Scales the number of worker nodes up and down based on pending/underused pods, driving the cluster's Cluster API MachineDeployments. Because EntKube-provisioned clusters pivot to self-managed (their CAPI resources live in-cluster), the autoscaler runs in-cluster in clusterapi mode. Per-pool bounds come from the min/max you set on each worker pool, applied as MachineDeployment annotations during provisioning.",
            Icon = "bi-arrows-expand",
            Category = "Autoscaling",
            HelmRepoUrl = "https://kubernetes.github.io/autoscaler",
            HelmChartName = "cluster-autoscaler",
            HelmChartVersion = "9.43.2",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "cluster-autoscaler",
            InstallTimeout = "15m0s",
            DetectionResource = new DetectionResource("apps", "v1", "deployments", "cluster-autoscaler"),
            DefaultValues = """
                # Drive Cluster API MachineDeployments. The cluster is self-managed after the
                # provisioning pivot, so both the CAPI resources and the workloads are in this
                # same cluster (incluster-incluster). Node-group bounds are read from the
                # MachineDeployment autoscaler annotations EntKube writes during provisioning.
                cloudProvider: clusterapi
                clusterAPIMode: incluster-incluster
                extraArgs:
                  balance-similar-node-groups: "true"
                  skip-nodes-with-system-pods: "false"
                  scale-down-unneeded-time: 10m
                # The chart's default ClusterRole doesn't grant access to Cluster API resources,
                # which the clusterapi provider must read and scale. Append those rules so the
                # autoscaler can drive MachineDeployments (and their scale subresource).
                rbac:
                  create: true
                  additionalRules:
                    - apiGroups: ["cluster.x-k8s.io"]
                      resources:
                        - machinedeployments
                        - machinedeployments/scale
                        - machines
                        - machinesets
                        - machinepools
                        - machinepools/scale
                      verbs: ["get", "list", "update", "watch", "patch"]
                """,
            FormFields = []
        },

        // ── Nodes ──

        new CatalogEntry
        {
            Key = "kured",
            DisplayName = "Kured (Reboot Daemon)",
            Description = "Reboots nodes after the operating system installs updates that need it, one node at a time: cordon, drain (respecting PodDisruptionBudgets), reboot, uncordon. For clusters whose nodes patch their own OS: kubeadm and EntKube-provisioned clusters, and managed node pools with unattended upgrades. Managed pools that replace node images instead (GKE, EKS) do not need it.",
            Icon = "bi-arrow-counterclockwise",
            Category = "Nodes",
            HelmRepoUrl = "https://kubereboot.github.io/charts",
            HelmChartName = "kured",
            HelmChartVersion = "6.1.0",
            DefaultNamespace = "kube-system",
            DefaultReleaseName = "kured",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "start-time", Label = "Reboot Window Start",
                    YamlPath = "configuration.startTime", Type = FormFieldType.Text,
                    DefaultValue = "1:00", Placeholder = "e.g. 1:00, 22:00",
                    HelpText = "Nodes are only rebooted between this time and the window end, in the time zone below."
                },
                new ComponentFormField
                {
                    Key = "end-time", Label = "Reboot Window End",
                    YamlPath = "configuration.endTime", Type = FormFieldType.Text,
                    DefaultValue = "5:00", Placeholder = "e.g. 5:00, 6:00"
                },
                new ComponentFormField
                {
                    Key = "time-zone", Label = "Time Zone",
                    YamlPath = "configuration.timeZone", Type = FormFieldType.Text,
                    DefaultValue = "Europe/Stockholm", Placeholder = "e.g. Europe/Stockholm, UTC"
                },
                new ComponentFormField
                {
                    Key = "prometheus-url", Label = "Prometheus URL (blocks reboots while alerts fire)",
                    YamlPath = "configuration.prometheusUrl", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "e.g. http://kube-prometheus-stack-prometheus.monitoring:9090",
                    HelpText = "When set, a node is not rebooted while any alert is firing, so a reboot never lands on top of an incident."
                },
                new ComponentFormField
                {
                    Key = "sentinel-command", Label = "Reboot-Needed Command (RHEL-family nodes)",
                    YamlPath = "configuration.rebootSentinelCommand", Type = FormFieldType.Text,
                    DefaultValue = "", Placeholder = "e.g. sh -c \"! needs-restarting --reboothint\"",
                    HelpText = "Debian and Ubuntu nodes signal a needed reboot with /var/run/reboot-required, which is the default. RHEL, Rocky and Alma do not write that file; give a command that succeeds when a reboot is needed."
                }
            ],
            DefaultValues = """
                configuration:
                  # Reboot nights only. Without a window kured reboots at any hour, including office hours.
                  startTime: "1:00"
                  endTime: "5:00"
                  timeZone: "Europe/Stockholm"
                  # One node at a time.
                  concurrency: 1
                  # A PodDisruptionBudget that never allows eviction would otherwise hold the drain open for
                  # ever. On timeout kured gives up on this node for now (forceReboot stays false: it never
                  # reboots through a failed drain) and tries again on a later check.
                  drainTimeout: "30m"
                  forceReboot: false
                  # A node that dies holding the reboot lock would otherwise stop every other reboot for good.
                  lockTtl: "2h"
                  # Keep new pods off a node that is about to go down.
                  preferNoScheduleTaint: "weave.works/kured-node-reboot"
                  annotateNodes: true

                resources:
                  requests:
                    cpu: 10m
                    memory: 32Mi
                  limits:
                    memory: 128Mi
                """
        },

        new CatalogEntry
        {
            Key = "gpu-operator",
            DisplayName = "NVIDIA GPU Operator",
            Description = "Makes NVIDIA GPUs schedulable: installs the driver, container toolkit and device plugin on GPU nodes (found by node-feature-discovery), plus DCGM metrics and MIG support, so pods can request nvidia.com/gpu. On AKS, GKE and EKS, create GPU node pools without the provider's own driver, or turn driver installation off here, since only one driver can own the GPU.",
            Icon = "bi-gpu-card",
            Category = "Nodes",
            HelmRepoUrl = "https://helm.ngc.nvidia.com/nvidia",
            HelmChartName = "gpu-operator",
            HelmChartVersion = "v26.7.2",
            DefaultNamespace = "gpu-operator",
            DefaultReleaseName = "gpu-operator",
            InstallTimeout = "15m0s",
            // Owned by the GPU operator alone; a cluster with it installed some other way is found by it.
            DetectionCrds = ["clusterpolicies.nvidia.com"],
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "install-driver", Label = "Install NVIDIA Driver",
                    YamlPath = "driver.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "true",
                    HelpText = "Turn off where the node image already carries the driver (AKS, GKE and EKS GPU images, or nodes prepared by hand). Two drivers cannot share a GPU."
                },
                new ComponentFormField
                {
                    Key = "service-monitor", Label = "Create ServiceMonitor for GPU Metrics",
                    YamlPath = "dcgmExporter.serviceMonitor.enabled", Type = FormFieldType.Toggle,
                    DefaultValue = "false",
                    HelpText = "Lets kube-prometheus-stack scrape per-GPU utilisation, memory and temperature. Needs the Prometheus Operator CRDs."
                }
            ],
            DefaultValues = """
                driver:
                  enabled: true

                dcgmExporter:
                  serviceMonitor:
                    enabled: false

                operator:
                  resources:
                    requests:
                      cpu: 200m
                      memory: 128Mi
                    limits:
                      memory: 350Mi
                """
        },
    ];

    /// <summary>
    /// Returns a mapping of subchart release names to their parent catalog key.
    /// For example: {"plugin-barman-cloud" → "cloudnative-pg"}.
    /// Used during scan to identify releases that are subcharts of a parent.
    /// </summary>
    public static Dictionary<string, string> GetSubchartParents()
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);

        foreach (CatalogEntry entry in Entries)
        {
            foreach (ComponentFormField field in entry.FormFields)
            {
                // Only a subchart's switch names a release; a value set in its values does not.
                if (field.IsSubchartToggle)
                {
                    result[field.Subchart!] = entry.Key;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Looks up a catalog entry by its key. Returns null if not found.
    /// </summary>
    public static CatalogEntry? GetByKey(string key)
    {
        return Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the catalog entry for a stored component. Components registered from
    /// the catalog store the catalog Key as their name, so <see cref="GetByKey"/>
    /// matches directly. Scan-imported components store the Helm release name instead
    /// (e.g. "cnpg" rather than "cloudnative-pg"), so we fall back to
    /// <see cref="FindByRelease"/> — matching on release/chart name. This keeps title,
    /// icon, form fields, install timeout, and other catalog-derived behaviour
    /// consistent regardless of how the component was added. Returns null if unknown.
    /// </summary>
    public static CatalogEntry? ResolveForComponent(string componentName, string? helmChartName)
    {
        return GetByKey(componentName) ?? FindByRelease(componentName, helmChartName);
    }

    /// <summary>
    /// Finds a catalog entry that matches a discovered Helm release by checking
    /// the release name against the catalog Key, DefaultReleaseName, and HelmChartName.
    /// </summary>
    public static CatalogEntry? FindByRelease(string releaseName, string? chartName)
    {
        // First try exact matches on Key, DefaultReleaseName, or HelmChartName == releaseName.

        CatalogEntry? exact = Entries.FirstOrDefault(e =>
            string.Equals(e.Key, releaseName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.DefaultReleaseName, releaseName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.HelmChartName, releaseName, StringComparison.OrdinalIgnoreCase));

        if (exact is not null)
        {
            return exact;
        }

        // Match by chart name. When a single entry owns the chart this is unambiguous;
        // when several share it (e.g. "istio" and "istio-internal" both use "gateway"),
        // disambiguate by the external/internal qualifier in the release name so custom
        // release names resolve to the correct entry instead of just the first one listed.

        if (!string.IsNullOrEmpty(chartName))
        {
            List<CatalogEntry> chartMatches = Entries
                .Where(e => string.Equals(e.HelmChartName, chartName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (chartMatches.Count == 1)
            {
                return chartMatches[0];
            }

            if (chartMatches.Count > 1)
            {
                CatalogEntry? qualified = chartMatches.FirstOrDefault(e => MatchesByChartQualifier(releaseName, e));

                if (qualified is not null)
                {
                    return qualified;
                }

                // Ambiguous chart with no qualifier hint — fall through to partial matching
                // rather than guessing at the first sibling.
            }
        }

        // Fall back to partial matching — the release name might contain the
        // catalog's DefaultReleaseName or Key as a substring, or vice versa.
        // For example, release "cloudnative-pg-cnpg" matching entry with Key "cloudnative-pg".

        //
        // Except when the release's own chart is a sibling of the entry's chart: release
        // "seaweedfs-csi-driver" of chart "seaweedfs-csi-driver" contains "seaweedfs", but it is
        // the CSI driver, not a SeaweedFS cluster. Resolving it to the seaweedfs entry would record
        // the wrong chart on import and offer an "upgrade" that replaces the driver with a cluster.

        return Entries.FirstOrDefault(e =>
            !IsSiblingChart(chartName, e)
            && ((!string.IsNullOrEmpty(e.DefaultReleaseName)
                    && (releaseName.Contains(e.DefaultReleaseName, StringComparison.OrdinalIgnoreCase)
                        || e.DefaultReleaseName.Contains(releaseName, StringComparison.OrdinalIgnoreCase)))
                || releaseName.Contains(e.Key, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The release's chart is a different chart from the entry's family, named
    /// <c>&lt;entry chart&gt;-something</c> (seaweedfs-csi-driver, seaweedfs-operator).
    /// </summary>
    private static bool IsSiblingChart(string? chartName, CatalogEntry entry) =>
        !string.IsNullOrEmpty(chartName)
        && !string.IsNullOrEmpty(entry.HelmChartName)
        && chartName.StartsWith(entry.HelmChartName + "-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Distinguishing qualifiers for catalog entries that share a Helm chart. The Istio
    /// external and internal gateways are both the "gateway" chart, separated only by these
    /// words in their Key/DefaultReleaseName. Real deployments pick custom release names
    /// (e.g. "istio-gw-external"), so matching falls back to this qualifier.
    /// </summary>
    private static readonly string[] ChartQualifiers = ["external", "internal"];

    /// <summary>
    /// True when <paramref name="releaseName"/> carries the same external/internal qualifier
    /// as <paramref name="entry"/> (via its Key or DefaultReleaseName) and none of the
    /// conflicting qualifiers — so "istio-gw-internal" matches the internal entry but not the
    /// external one. Returns false for entries that don't carry a qualifier at all.
    /// </summary>
    private static bool MatchesByChartQualifier(string releaseName, CatalogEntry entry)
    {
        string? entryQualifier = ChartQualifiers.FirstOrDefault(q =>
            entry.Key.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (entry.DefaultReleaseName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));

        if (entryQualifier is null)
        {
            return false;
        }

        bool releaseHasEntryQualifier = releaseName.Contains(entryQualifier, StringComparison.OrdinalIgnoreCase);
        bool releaseHasConflictingQualifier = ChartQualifiers.Any(q =>
            !string.Equals(q, entryQualifier, StringComparison.OrdinalIgnoreCase)
            && releaseName.Contains(q, StringComparison.OrdinalIgnoreCase));

        return releaseHasEntryQualifier && !releaseHasConflictingQualifier;
    }

    /// <summary>
    /// Checks whether a component (by name and optional chart/release info) matches
    /// a given catalog entry. This handles cases where the Helm release name on
    /// the cluster differs from the catalog's DefaultReleaseName — e.g. a release
    /// named "istio-ingress" matching catalog entry with DefaultReleaseName "istio-ingress-external".
    /// </summary>
    public static bool IsComponentMatch(string componentName, CatalogEntry entry,
        string? helmChartName = null, string? releaseName = null)
    {
        // Direct match on Key or DefaultReleaseName.
        // Intentionally does NOT match componentName against entry.HelmChartName —
        // that path would cause "cert-manager" to match the letsencrypt-issuer entry.
        // HelmChartName matching is handled below via the component's own HelmChartName field.

        if (string.Equals(componentName, entry.Key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(componentName, entry.DefaultReleaseName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Match by the component's Helm chart name (set during import from catalog enrichment).
        // For example, component with HelmChartName "gateway" matches catalog entry with HelmChartName "gateway".

        if (!string.IsNullOrEmpty(helmChartName)
            && string.Equals(helmChartName, entry.HelmChartName, StringComparison.OrdinalIgnoreCase))
        {
            // Chart name alone is ambiguous when multiple catalog entries share the same chart
            // (e.g. "istio" and "istio-internal" both use the "gateway" chart).
            // Disambiguate using the release name when both sides have one.
            if (!string.IsNullOrEmpty(releaseName) && !string.IsNullOrEmpty(entry.DefaultReleaseName))
            {
                return string.Equals(releaseName, entry.DefaultReleaseName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(releaseName, entry.Key, StringComparison.OrdinalIgnoreCase)
                    // Real deployments use custom release names (e.g. "istio-gw-external") that
                    // don't equal the catalog default, so fall back to the external/internal
                    // qualifier that distinguishes the sibling entries.
                    || MatchesByChartQualifier(releaseName, entry);
            }
            return true;
        }

        // Match by the component's ReleaseName if stored separately from Name.

        if (!string.IsNullOrEmpty(releaseName)
            && (string.Equals(releaseName, entry.Key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(releaseName, entry.DefaultReleaseName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a list of component names (with optional chart names) to their catalog keys.
    /// For example, if "cnpg" is installed, this returns "cloudnative-pg" (the catalog key).
    /// Components that don't match any catalog entry keep their original name.
    /// This ensures dependency checks work correctly for imported components.
    /// </summary>
    public static List<string> ResolveInstalledKeys(IEnumerable<(string Name, string? HelmChartName, string? ReleaseName)> components)
    {
        List<string> resolved = [];

        foreach ((string name, string? chartName, string? releaseName) in components)
        {
            // Prefer a direct key/releaseName match to avoid HelmChartName collisions.
            // Example: letsencrypt-issuer has HelmChartName="cert-manager", so a fuzzy
            // first-match would incorrectly resolve it to the cert-manager catalog entry.
            CatalogEntry? match =
                Entries.FirstOrDefault(e =>
                    string.Equals(name, e.Key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, e.DefaultReleaseName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(releaseName)
                        && (string.Equals(releaseName, e.Key, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(releaseName, e.DefaultReleaseName, StringComparison.OrdinalIgnoreCase))))
                ?? Entries.FirstOrDefault(e => IsComponentMatch(name, e, chartName, releaseName));

            resolved.Add(match?.Key ?? name);
        }

        return resolved;
    }

    /// <summary>
    /// Returns catalog entries grouped by category, in the order they appear.
    /// </summary>
    public static IReadOnlyList<IGrouping<string, CatalogEntry>> GetByCategory()
    {
        // Retired entries stay in Entries so they remain resolvable for the installs that still
        // exist; they are simply not offered any more. See CatalogEntry.Retired.
        return Entries.Where(e => !e.Retired).GroupBy(e => e.Category).ToList();
    }

    /// <summary>
    /// Checks which dependencies are satisfied and which are missing for a given
    /// catalog entry, based on the components already present on the cluster.
    /// Returns a result describing the status of each dependency.
    /// </summary>
    public static DependencyCheckResult CheckDependencies(
        CatalogEntry entry,
        IEnumerable<string> installedComponentNames,
        IReadOnlyDictionary<string, string>? formValues = null)
    {
        HashSet<string> installed = new(installedComponentNames, StringComparer.OrdinalIgnoreCase);
        List<string> missingDirect = [];
        List<DependencyRequirement> missingOneOf = [];

        // Check direct dependencies — all must be present.

        foreach (string dep in entry.Dependencies)
        {
            if (!installed.Contains(dep))
            {
                missingDirect.Add(dep);
            }
        }

        // Conditional dependencies — active only when their gating field has the trigger value.
        // Use the operator's current form selection, falling back to the field's default so the
        // dependency shows on the catalog card before the form is touched.
        foreach (ConditionalDependency cond in entry.ConditionalDependencies)
        {
            string? activeValue = formValues != null && formValues.TryGetValue(cond.WhenFieldKey, out string? v)
                ? v
                : entry.FormFields.FirstOrDefault(f => f.Key == cond.WhenFieldKey)?.DefaultValue;

            bool active = string.Equals(activeValue, cond.EqualsValue, StringComparison.OrdinalIgnoreCase);
            if (active && !installed.Contains(cond.DependencyKey) && !missingDirect.Contains(cond.DependencyKey))
            {
                missingDirect.Add(cond.DependencyKey);
            }
        }

        // Check one-of dependencies — at least one option must be present.

        foreach (DependencyRequirement req in entry.RequiresOneOf)
        {
            bool satisfied = req.Options.Any(opt => installed.Contains(opt));
            if (!satisfied)
            {
                missingOneOf.Add(req);
            }
        }

        return new DependencyCheckResult
        {
            IsSatisfied = missingDirect.Count == 0 && missingOneOf.Count == 0,
            MissingDependencies = missingDirect,
            MissingOneOfRequirements = missingOneOf
        };
    }

    /// <summary>
    /// Creates a ComponentRegistration from a catalog entry, pre-filling all
    /// the Helm details. The operator can then adjust the values before installing.
    /// </summary>
    public static ComponentRegistration ToRegistration(CatalogEntry entry)
    {
        return new ComponentRegistration
        {
            Name = entry.Key,
            ComponentType = entry.ComponentType,
            Namespace = entry.DefaultNamespace,
            HelmRepoUrl = entry.HelmRepoUrl,
            HelmChartName = entry.HelmChartName,
            HelmChartVersion = entry.HelmChartVersion,
            ReleaseName = entry.DefaultReleaseName ?? entry.Key,
            HelmValues = entry.DefaultValues
        };
    }
}

/// <summary>
/// Result of checking whether a catalog entry's dependencies are met
/// given the set of currently installed components on a cluster.
/// </summary>
public class DependencyCheckResult
{
    /// <summary>True if all dependencies are satisfied.</summary>
    public bool IsSatisfied { get; init; }

    /// <summary>Direct dependency keys that are not yet present.</summary>
    public IReadOnlyList<string> MissingDependencies { get; init; } = [];

    /// <summary>One-of requirements where none of the options are present.</summary>
    public IReadOnlyList<DependencyRequirement> MissingOneOfRequirements { get; init; } = [];
}
