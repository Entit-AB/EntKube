using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EntKube.Contracts.Delivery;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.Clusters;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Stops an install or upgrade to Kyverno 1.20 (chart 3.10) or later while the cluster still holds
/// policies that version does not execute, and says what to do about each.
///
/// <para>The chart refuses the same thing itself. Its refusal names a flag,
/// <c>upgrade.acknowledgeLegacyPoliciesNotEnforced</c>, that gets past it by leaving every one of those
/// policies in place and unenforced. EntKube never sets it. What it can do is replace its own policies,
/// which <see cref="KyvernoPolicyService.ApplyToNamespaceAsync"/> does on any cluster that serves the
/// CEL kinds, so this points there.</para>
///
/// <para>An operator who has set the flag in the component's values has decided, and is let through.</para>
///
/// <para><b>It says which button, and where there is none.</b> "Press Apply" is only an answer for a
/// policy an apply touches: one in a namespace an environment's app deployments use, of a type enabled
/// in that environment. The refusal used to send every policy with a built-in name to Apply, so an
/// operator could press it, see every row succeed, and be refused again with the same list and no way
/// to tell why. Each policy is now sorted by what will actually happen to it — see
/// <see cref="Describe"/>.</para>
/// </summary>
public class KyvernoUpgradeGuard(
    IDbContextFactory<CatalogDbContext> dbFactory,
    IClusterClientFactory clusterClients,
    IDeliveryApi delivery)
{
    /// <summary>Last chart line that runs both generations, which is where the move has to happen.</summary>
    private const string LastDualChart = "3.9";

    private static readonly (string Kind, string Resource)[] LegacyKinds =
    [
        ("ClusterPolicy", "clusterpolicies.kyverno.io"),
        ("Policy", "policies.kyverno.io"),
        ("CleanupPolicy", "cleanuppolicies.kyverno.io"),
        ("ClusterCleanupPolicy", "clustercleanuppolicies.kyverno.io"),
        ("PolicyException", "policyexceptions.kyverno.io"),
    ];

    /// <summary>Why the operation must not start, or null when it may.</summary>
    /// <param name="tenantId">Whose component.</param>
    public async Task<string?> DescribeLegacyPolicyConflictAsync(
        Guid tenantId, Guid componentId, CancellationToken ct = default)
    {
        ClusterComponent? component;
        await using (CatalogDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            component = await db.ClusterComponents
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == componentId && c.Cluster.TenantId == tenantId, ct);
        }

        if (component is null || component.HelmChartName != "kyverno") return null;

        // No recorded version installs whatever is newest, which is past the cut-off.
        if (!string.IsNullOrWhiteSpace(component.HelmChartVersion)
            && !KyvernoApi.RetiresLegacy(component.HelmChartVersion))
            return null;

        if (component.HelmValues is { } values
            && Regex.IsMatch(values, @"^\s*acknowledgeLegacyPoliciesNotEnforced:\s*true\b", RegexOptions.Multiline))
            return null;

        IClusterClient? cluster = await clusterClients.ForAsync(tenantId, component.ClusterId, ct);
        if (cluster is null) return null;

        List<(string Kind, string? Namespace, string Name)> found = [];
        foreach ((string kind, string resource) in LegacyKinds)
        {
            string json;
            try
            {
                json = await cluster.GetJsonAllNamespacesAsync(resource, ct: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not served, or not readable. The chart makes the same check, so nothing is let
                // through by leaving this one to it.
                continue;
            }

            found.AddRange(Names(json).Select(n => (kind, n.Namespace, n.Name)));
        }

        if (found.Count == 0) return null;

        KyvernoApi api = await KyvernoApi.ReadAsync(cluster, ct);

        // Where this tenant's Policy Enforcement reaches on the cluster, so each policy found can be
        // told apart: one an apply replaces, one it leaves, one it never gets to.
        IReadOnlyList<PolicyEnforcementScope> scopes =
            await delivery.GetPolicyEnforcementScopesAsync(tenantId, component.ClusterId, ct);

        return Describe(component.HelmChartVersion, api, found, scopes);
    }

    /// <summary>
    /// The operator's message. Static so its sorting of policies can be tested without a cluster.
    ///
    /// <para>Every policy found lands in exactly one of four groups, and the group is the instruction:
    /// replaced by Apply in a named environment; EntKube's but not enabled where its namespace belongs,
    /// so Apply leaves it; EntKube's by name but in a namespace nothing in EntKube writes to, so only a
    /// delete removes it; and not EntKube's at all.</para>
    /// </summary>
    /// <param name="scopes">Where the tenant's Policy Enforcement reaches on this cluster.</param>
    public static string Describe(
        string? targetChart, KyvernoApi api, IReadOnlyList<(string Kind, string? Namespace, string Name)> found,
        IReadOnlyList<PolicyEnforcementScope> scopes)
    {
        List<(string Kind, string? Namespace, string Name)> ours = found.Where(IsBuiltIn).ToList();
        List<(string Kind, string? Namespace, string Name)> others = found.Where(f => !IsBuiltIn(f)).ToList();

        // The environments with any footprint here, by name. The cluster-wide policy is theirs to
        // reconcile, whichever of them presses Apply.
        List<string> environments = scopes.Select(s => s.EnvironmentName).Distinct().Order(StringComparer.Ordinal).ToList();

        // Sort each of EntKube's namespaced policies by what an apply would do with it.
        List<(string Environment, (string Kind, string? Namespace, string Name) Policy)> replaced = [];
        List<(string Environment, (string Kind, string? Namespace, string Name) Policy)> notEnabled = [];
        List<(string Kind, string? Namespace, string Name)> unreached = [];
        List<(string Kind, string? Namespace, string Name)> clusterWide = [];

        foreach ((string Kind, string? Namespace, string Name) policy in ours)
        {
            if (policy.Kind == "ClusterPolicy")
            {
                // One object for the whole cluster. Any environment's apply rewrites or removes it;
                // with no environment here at all, nothing does.
                if (environments.Count > 0)
                {
                    clusterWide.Add(policy);
                }
                else
                {
                    unreached.Add(policy);
                }

                continue;
            }

            List<PolicyEnforcementScope> owners = scopes
                .Where(s => string.Equals(s.Namespace, policy.Namespace, StringComparison.Ordinal))
                .OrderBy(s => s.EnvironmentName, StringComparer.Ordinal)
                .ToList();

            if (owners.Count == 0)
            {
                unreached.Add(policy);
                continue;
            }

            PolicyEnforcementScope? enabledIn = owners.FirstOrDefault(o => o.EnabledPolicyNames.Contains(policy.Name));

            if (enabledIn is not null)
            {
                replaced.Add((enabledIn.EnvironmentName, policy));
            }
            else
            {
                notEnabled.Add((owners[0].EnvironmentName, policy));
            }
        }

        StringBuilder text = new();
        text.AppendLine($"Kyverno {targetChart ?? "(newest)"} was not installed: this cluster has {found.Count} "
            + "kyverno.io policies, and Kyverno stopped executing those in 1.20 (chart 3.10). "
            + "Nothing was changed; the Kyverno already running still enforces them.");

        if (api.Error is not null)
        {
            text.AppendLine().AppendLine(api.Error);
        }
        else if (!api.CelServed)
        {
            text.AppendLine().AppendLine($"The running Kyverno ({api.ChartVersion ?? "version unknown"}) does not "
                + $"serve the replacement policy kinds. Upgrade it to chart {LastDualChart}.x first, which runs both.");
        }

        if (replaced.Count > 0)
        {
            text.AppendLine().AppendLine($"{Count(replaced.Count)} replaced by EntKube. Open Policy Enforcement for the "
                + "environment named and press Apply to all namespaces: each is replaced, and the old one is removed "
                + "once its replacement is enforced.");
            AppendByEnvironment(text, replaced);
        }

        if (clusterWide.Count > 0)
        {
            text.AppendLine().AppendLine($"ClusterPolicy {string.Join(", ", clusterWide.Select(p => p.Name))} is cluster-wide: "
                + $"pressing Apply to all namespaces in {string.Join(" or ", environments)} replaces it, or removes it "
                + "where no environment has it enabled.");
        }

        if (notEnabled.Count > 0)
        {
            text.AppendLine().AppendLine($"{Count(notEnabled.Count)} not enabled in the environment its namespace belongs to, "
                + "so Apply leaves it where it is and says nothing about it. In Policy Enforcement for the environment "
                + "named, press Detect applied (which enables what is on the cluster) and then Apply to all namespaces; "
                + "or delete it if it is not wanted.");
            AppendByEnvironment(text, notEnabled);
        }

        if (unreached.Count > 0)
        {
            text.AppendLine().AppendLine($"{Count(unreached.Count)} in a namespace that no app deployment of this tenant uses "
                + "on this cluster, so no Apply ever reaches it and nothing in EntKube will replace it. If the "
                + "namespace belongs to an app, deploy or import that app here first. Otherwise delete "
                + (unreached.Count == 1 ? "it" : "them") + ":");
            AppendGrouped(text, unreached);
            AppendDeleteCommands(text, unreached);
        }

        if (others.Count > 0)
        {
            text.AppendLine().AppendLine($"{Count(others.Count)} not EntKube's and cannot be converted automatically. Rewrite each as a "
                + "policies.kyverno.io/v1 policy and delete the old one "
                + "(https://kyverno.io/docs/guides/migration-to-cel/).");
            AppendGrouped(text, others);
        }

        return text.ToString().TrimEnd();
    }

    private static string Count(int count) => count == 1 ? "1 is" : $"{count} are";

    private static void AppendByEnvironment(
        StringBuilder text, IEnumerable<(string Environment, (string Kind, string? Namespace, string Name) Policy)> policies)
    {
        foreach (IGrouping<string, (string Environment, (string Kind, string? Namespace, string Name) Policy)> environment
                 in policies.GroupBy(p => p.Environment).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            text.AppendLine($"  {environment.Key}:");
            AppendGrouped(text, environment.Select(p => p.Policy), indent: "    ");
        }
    }

    private static void AppendGrouped(
        StringBuilder text, IEnumerable<(string Kind, string? Namespace, string Name)> policies, string indent = "  ")
    {
        foreach (var group in policies.GroupBy(p => (p.Kind, p.Namespace))
                     .OrderBy(g => g.Key.Kind, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.Namespace, StringComparer.Ordinal))
        {
            string where = group.Key.Namespace is null ? "" : $" in {group.Key.Namespace}";
            text.AppendLine($"{indent}{group.Key.Kind}{where}: "
                + string.Join(", ", group.Select(p => p.Name).Order(StringComparer.Ordinal)));
        }
    }

    /// <summary>
    /// The exact commands that remove the policies nothing in EntKube reaches. Each one is named, so
    /// the command cannot take a policy of somebody else's that happens to share the namespace.
    /// </summary>
    private static void AppendDeleteCommands(
        StringBuilder text, IEnumerable<(string Kind, string? Namespace, string Name)> policies)
    {
        foreach (var group in policies.GroupBy(p => (p.Kind, p.Namespace))
                     .OrderBy(g => g.Key.Kind, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.Namespace, StringComparer.Ordinal))
        {
            string resource = LegacyKinds.First(k => k.Kind == group.Key.Kind).Resource;
            string where = group.Key.Namespace is null ? "" : $" -n {group.Key.Namespace}";

            text.AppendLine($"  kubectl delete {resource}{where} "
                + string.Join(" ", group.Select(p => p.Name).Order(StringComparer.Ordinal)));
        }
    }

    private static bool IsBuiltIn((string Kind, string? Namespace, string Name) policy) => policy.Kind switch
    {
        "Policy" => Enum.GetValues<KyvernoPolicyType>()
            .Any(t => KyvernoCelPolicyBuilder.NameOf(t) == policy.Name),
        "ClusterPolicy" => policy.Name == KyvernoPolicyService.ClusterRbacPolicyName,
        _ => false,
    };

    private static IEnumerable<(string? Namespace, string Name)> Names(string listJson)
    {
        using JsonDocument doc = JsonDocument.Parse(listJson);
        List<(string?, string)> names = [];

        if (doc.RootElement.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("metadata", out JsonElement meta)
                    || !meta.TryGetProperty("name", out JsonElement name))
                    continue;

                names.Add((
                    meta.TryGetProperty("namespace", out JsonElement ns) ? ns.GetString() : null,
                    name.GetString()!));
            }
        }

        return names;
    }
}
