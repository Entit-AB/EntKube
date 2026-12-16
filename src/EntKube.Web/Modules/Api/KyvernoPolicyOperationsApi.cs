using System.Text.RegularExpressions;
using EntKube.Contracts.Delivery;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Delivery's implementation of <see cref="IKyvernoPolicyOperations"/>: the Governance tab's Kyverno
/// policies, for a caller that has no page.
///
/// <para>The story: an agent asks to tighten what an environment admits. First we make sure the
/// environment is the tenant's — every answer about another tenant's is "not found". Then we check
/// the request the way the tab's form does, because the service behind the tab trusts its form:
/// a policy type it knows, a mode it knows, the list a list-taking policy needs and nothing it
/// would ignore. Only then does <see cref="KyvernoPolicyService"/> store or apply anything.</para>
/// </summary>
public sealed partial class KyvernoPolicyOperationsApi(
    IDbContextFactory<DeliveryDbContext> dbFactory,
    KyvernoPolicyService policies,
    KyvernoPolicyReportService reports) : IKyvernoPolicyOperations
{
    /// <summary>The built-in policies that take a list: registries, or labels.</summary>
    private static readonly HashSet<KyvernoPolicyType> ListTypes =
        [KyvernoPolicyType.RestrictImageRegistries, KyvernoPolicyType.RequirePodLabels];

    public async Task<KyvernoPolicyList?> ListAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return null;
        }

        List<KyvernoPolicy> stored = await policies.GetPoliciesAsync(tenantId, environmentId, ct);
        bool installed = await policies.IsKyvernoAvailableAsync(tenantId, environmentId, ct);

        return new KyvernoPolicyList(installed, [.. stored.Select(View)]);
    }

    public async Task<KyvernoResults?> GetResultsAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return null;
        }

        // Read live, namespace by namespace. A namespace that could not be read is a gap, and a gap
        // makes the answer incomplete — so an empty report never passes for a clean one.
        KyvernoReportOverview overview = await reports.GetOverviewAsync(tenantId, environmentId, ct);

        return new KyvernoResults(
            overview.IsComplete, overview.NamespacesAsked, overview.NamespacesRead,
            [.. overview.Policies.Select(p => new KyvernoPolicyResult(
                p.Policy, p.Pass, p.Fail, p.Warn, p.Error, p.Skip,
                [.. p.Findings.Select(f => new KyvernoFinding(
                    f.Cluster, f.Namespace, f.Rule, f.Result, f.Message, f.Severity,
                    f.ResourceKind, f.ResourceName, f.Timestamp))]))],
            [.. overview.Gaps.Select(g => new KyvernoReportGap(g.Cluster, g.Namespace, g.Reason))]);
    }

    public async Task<KyvernoPolicyChange> SetAsync(
        Guid tenantId, Guid environmentId, string policyType, string? mode,
        IReadOnlyList<string>? values, ImageSignatureRules? signatures, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return new KyvernoPolicyChange(GovernanceOutcome.NotFound, null, null, null);
        }

        // Which policy, and how strictly. A custom policy is not switched on here: it is YAML, added
        // under kyverno:manage.
        if (WhyNotABuiltIn(policyType, out KyvernoPolicyType type) is { } notBuiltIn)
        {
            return Invalid(notBuiltIn);
        }

        if (mode is null || !TryParseMode(mode, out KyvernoValidationFailureAction failureAction))
        {
            return Invalid("Say how strictly: mode is Audit (report what it would refuse) or Enforce (refuse it).");
        }

        // What the policy is configured with. Each built-in takes exactly one shape — a list, signing
        // rules, or nothing — and is refused anything it would silently ignore.
        (string? configuration, string? wrong) = Configure(type, values, signatures);

        if (wrong is not null)
        {
            return Invalid(wrong);
        }

        // We remember how it stood, so a caller that relaxed the wrong policy can put it back.
        KyvernoPolicy? before = await FindBuiltInAsync(tenantId, environmentId, type, ct);
        KyvernoPolicyView? previous = before is null ? null : View(before);

        KyvernoPolicy after = await policies.EnablePolicyAsync(tenantId, environmentId, type, failureAction, configuration, ct);

        return new KyvernoPolicyChange(GovernanceOutcome.Done, null, previous, View(after));
    }

    public async Task<KyvernoPolicyChange> DisableAsync(
        Guid tenantId, Guid environmentId, string policyType, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return new KyvernoPolicyChange(GovernanceOutcome.NotFound, null, null, null);
        }

        if (WhyNotABuiltIn(policyType, out KyvernoPolicyType type) is { } notBuiltIn)
        {
            return Invalid(notBuiltIn);
        }

        // A policy that is not on is not found: there is nothing to switch off.
        KyvernoPolicy? existing = await FindBuiltInAsync(tenantId, environmentId, type, ct);

        if (existing is null)
        {
            return new KyvernoPolicyChange(GovernanceOutcome.NotFound, null, null, null);
        }

        await policies.DeletePolicyAsync(tenantId, existing.Id, ct);

        return new KyvernoPolicyChange(GovernanceOutcome.Done, null, View(existing), null);
    }

    public async Task<KyvernoCustomPolicyAdded> AddCustomAsync(
        Guid tenantId, Guid environmentId, string name, string? mode, string yaml, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return new KyvernoCustomPolicyAdded(GovernanceOutcome.NotFound, null, null);
        }

        // The name is the policy's handle on the page, stored lower-case; it has to be one Kubernetes
        // would accept and not one the environment already uses.
        string normalized = (name ?? "").Trim().ToLowerInvariant();

        if (!DnsLabel().IsMatch(normalized))
        {
            return new KyvernoCustomPolicyAdded(GovernanceOutcome.Invalid,
                "A name is lower-case letters, digits and hyphens, starting and ending with a letter or digit, at most 63 characters.", null);
        }

        // A policy starts by reporting, as on the page, unless the caller says to enforce it.
        KyvernoValidationFailureAction failureAction = KyvernoValidationFailureAction.Audit;

        if (mode is not null && !TryParseMode(mode, out failureAction))
        {
            return new KyvernoCustomPolicyAdded(GovernanceOutcome.Invalid, "Mode is Audit or Enforce.", null);
        }

        await using (DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            bool taken = await db.KyvernoPolicies.AnyAsync(p =>
                p.TenantId == tenantId && p.EnvironmentId == environmentId
                && p.PolicyType == KyvernoPolicyType.Custom && p.Name == normalized, ct);

            if (taken)
            {
                return new KyvernoCustomPolicyAdded(GovernanceOutcome.Refused,
                    $"This environment already has a custom policy named '{normalized}'.", null);
            }
        }

        // It must be a validating policy and nothing else. The service refuses anything else, for the
        // page and for us alike, with the reason.
        KyvernoPolicy added;

        try
        {
            added = await policies.AddCustomPolicyAsync(tenantId, environmentId, normalized, failureAction, yaml, ct);
        }
        catch (InvalidOperationException refused)
        {
            return new KyvernoCustomPolicyAdded(GovernanceOutcome.Invalid, refused.Message, null);
        }

        return new KyvernoCustomPolicyAdded(GovernanceOutcome.Done, null, View(added));
    }

    public async Task<GovernanceOutcome> RemoveCustomAsync(
        Guid tenantId, Guid environmentId, Guid policyId, CancellationToken ct = default)
    {
        // Only a custom policy, and only this environment's: a built-in one is switched off by its
        // type, and one named through another environment is not found.
        await using (DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            bool ours = await db.KyvernoPolicies.AnyAsync(p =>
                p.Id == policyId && p.TenantId == tenantId && p.EnvironmentId == environmentId
                && p.PolicyType == KyvernoPolicyType.Custom, ct);

            if (!ours)
            {
                return GovernanceOutcome.NotFound;
            }
        }

        return await policies.DeletePolicyAsync(tenantId, policyId, ct) ? GovernanceOutcome.Done : GovernanceOutcome.NotFound;
    }

    public async Task<GovernanceApply?> ApplyAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return null;
        }

        List<(string Target, bool Success, string Output)> results =
            await policies.ApplyToEnvironmentAsync(tenantId, environmentId, ct);

        return new GovernanceApply([.. results.Select(r => new GovernanceApplyTarget(r.Target, r.Success, r.Output))]);
    }

    public async Task<KyvernoDetection?> DetectAsync(Guid tenantId, Guid environmentId, CancellationToken ct = default)
    {
        if (!await EnvironmentIsTenantsAsync(tenantId, environmentId, ct))
        {
            return null;
        }

        KyvernoDiscoveryResult found = await policies.DiscoverPoliciesAsync(tenantId, environmentId, ct);

        return new KyvernoDetection(found.Detected, found.PolicyNames, found.Errors);
    }

    // ── The checks the form made ──

    private async Task<bool> EnvironmentIsTenantsAsync(Guid tenantId, Guid environmentId, CancellationToken ct)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Environments.AnyAsync(e => e.Id == environmentId && e.TenantId == tenantId, ct);
    }

    private async Task<KyvernoPolicy?> FindBuiltInAsync(
        Guid tenantId, Guid environmentId, KyvernoPolicyType type, CancellationToken ct)
    {
        await using DeliveryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.KyvernoPolicies.AsNoTracking().FirstOrDefaultAsync(p =>
            p.TenantId == tenantId && p.EnvironmentId == environmentId && p.PolicyType == type, ct);
    }

    /// <summary>
    /// Why a type name is not a built-in policy, or null when it is. Names only: an enum would also
    /// take "7", which no caller means.
    /// </summary>
    private static string? WhyNotABuiltIn(string policyType, out KyvernoPolicyType type)
    {
        type = default;

        string? known = Enum.GetNames<KyvernoPolicyType>()
            .FirstOrDefault(n => string.Equals(n, policyType, StringComparison.OrdinalIgnoreCase));

        if (known is null)
        {
            string builtIns = string.Join(", ", Enum.GetNames<KyvernoPolicyType>().Where(n => n != nameof(KyvernoPolicyType.Custom)));
            return $"'{policyType}' is not a policy type. The built-in ones are: {builtIns}.";
        }

        type = Enum.Parse<KyvernoPolicyType>(known);

        return type == KyvernoPolicyType.Custom
            ? "A custom policy is YAML: add it with AddCustomKyvernoPolicy and remove it by its id."
            : null;
    }

    private static bool TryParseMode(string mode, out KyvernoValidationFailureAction failureAction)
    {
        failureAction = default;

        string? known = Enum.GetNames<KyvernoValidationFailureAction>()
            .FirstOrDefault(n => string.Equals(n, mode.Trim(), StringComparison.OrdinalIgnoreCase));

        if (known is null)
        {
            return false;
        }

        failureAction = Enum.Parse<KyvernoValidationFailureAction>(known);
        return true;
    }

    /// <summary>The stored configuration a built-in policy is given, or why what was sent does not fit it.</summary>
    private static (string? Configuration, string? Wrong) Configure(
        KyvernoPolicyType type, IReadOnlyList<string>? values, ImageSignatureRules? signatures)
    {
        List<string> list = (values ?? []).Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).Distinct().ToList();

        if (ListTypes.Contains(type))
        {
            // Registries to allow, or labels to require: an empty list would refuse every image, or
            // require nothing, and neither is what switching it on means.
            if (signatures is not null)
            {
                return (null, $"{type} takes a list of values, not signing rules.");
            }

            if (list.Count == 0)
            {
                string what = type == KyvernoPolicyType.RestrictImageRegistries ? "the registries to allow" : "the labels to require";
                return (null, $"{type} needs values: {what}.");
            }

            return (KyvernoPolicyService.SerializeConfigList(list), null);
        }

        if (type == KyvernoPolicyType.VerifyImageSignatures)
        {
            if (list.Count > 0)
            {
                return (null, "VerifyImageSignatures takes signing rules, not values.");
            }

            KyvernoPolicyService.VerifyImagesConfig config = new()
            {
                ImagePatterns = [.. (signatures?.ImagePatterns ?? []).Select(p => p.Trim()).Where(p => p.Length > 0)],
                PublicKey = Blank(signatures?.PublicKey),
                Issuer = Blank(signatures?.Issuer),
                Subject = Blank(signatures?.Subject),
                Required = signatures?.Required ?? true,
            };

            return config.IsUsable
                ? (KyvernoPolicyService.SerializeVerifyImagesConfig(config), null)
                : (null, "Image signature verification needs at least one image pattern, and either a public key "
                    + "or a keyless issuer and subject.");
        }

        // Every other built-in has nothing to configure.
        return list.Count > 0 || signatures is not null
            ? (null, $"{type} takes no values or signing rules.")
            : (null, null);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static KyvernoPolicyChange Invalid(string why) => new(GovernanceOutcome.Invalid, why, null, null);

    private static KyvernoPolicyView View(KyvernoPolicy policy)
    {
        IReadOnlyList<string>? values = ListTypes.Contains(policy.PolicyType)
            ? KyvernoPolicyService.GetConfigList(policy)
            : null;

        ImageSignatureRules? signatures = null;

        if (policy.PolicyType == KyvernoPolicyType.VerifyImageSignatures)
        {
            KyvernoPolicyService.VerifyImagesConfig config = KyvernoPolicyService.GetVerifyImagesConfig(policy);
            signatures = new ImageSignatureRules(config.ImagePatterns, config.PublicKey, config.Issuer, config.Subject, config.Required);
        }

        return new KyvernoPolicyView(
            policy.Id, policy.PolicyType.ToString(), policy.ValidationFailureAction.ToString(), policy.Name,
            values, signatures, policy.PolicyType == KyvernoPolicyType.Custom ? policy.CustomYaml : null, policy.UpdatedAt);
    }

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]{0,61}[a-z0-9])?$")]
    private static partial Regex DnsLabel();
}
