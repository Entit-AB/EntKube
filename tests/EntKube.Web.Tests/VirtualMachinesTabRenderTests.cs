using System.Security.Claims;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Services › Virtual Machines as rendered: which cluster it opens on, and what it says about a cluster
/// without KubeVirt before anyone fills in a form that could not work there.
/// </summary>
public class VirtualMachinesTabRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid plain = Guid.NewGuid();
    private readonly Guid virtualized = Guid.NewGuid();

    private readonly ToastService toasts = new();

    // What the tenant page hands down. It can change while the page is open, which is the case the
    // handlers' own permission checks exist for.
    private readonly CascadingValueSource<EffectivePermissions> permissions = new(EffectivePermissions.Everything, isFixed: false);

    public VirtualMachinesTabRenderTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddCascadingValue<EffectivePermissions>(_ => permissions);

        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        // "a-plain" sorts first, so opening on the KubeVirt cluster is a choice the page makes.
        db.KubernetesClusters.AddRange(
            new KubernetesCluster { Id = plain, TenantId = tenantId, EnvironmentId = envId, Name = "a-plain", ApiServerUrl = "https://a:6443" },
            new KubernetesCluster { Id = virtualized, TenantId = tenantId, EnvironmentId = envId, Name = "b-virt", ApiServerUrl = "https://b:6443" });
        db.SaveChanges();

        VaultService vault = testDb.CreateVaultService();
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        testDb.SeedKubeconfigAsync(vault, tenantId, plain, TestKubeconfig.Valid).GetAwaiter().GetResult();
        testDb.SeedKubeconfigAsync(vault, tenantId, virtualized, TestKubeconfig.Valid).GetAwaiter().GetResult();

        k8s.Setup(x => x.GetJsonAllNamespacesAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("{\"items\":[]}");
        k8s.Setup(x => x.GetJsonAllNamespacesAsync("virtualmachines.kubevirt.io", It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                {"items":[{
                  "metadata": { "name": "web-01", "namespace": "vms" },
                  "spec": { "runStrategy": "Halted", "template": { "spec": { "domain": {} } } },
                  "status": { "printableStatus": "Stopped" }
                }]}
                """);

        Services.AddSingleton(new VirtualMachineService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Services.ClusterChanges.ClusterChangeGate(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                NullLogger<EntKube.Web.Services.ClusterChanges.ClusterChangeGate>.Instance),
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            NullLogger<VirtualMachineService>.Instance));
        EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate = new(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NullLogger<EntKube.Web.Services.ClusterChanges.ClusterChangeGate>.Instance);
        EntKube.Web.Services.Clusters.ClusterClientFactory clusters = new(testDb.Factory, k8s.Object);
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);
        Services.AddSingleton(new VmRouteService(testDb.Factory, catalog));
        Services.AddSingleton(new KubernetesOperationsService(
            testDb.Factory,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new KyvernoPolicyService(testDb.Factory, k8s.Object, clusters, gate, catalog,
                NullLogger<KyvernoPolicyService>.Instance),
            gate, clusters, catalog,
            new EntKube.Web.Services.Rollouts.NoOpRolloutStarter(),
            NullLogger<KubernetesOperationsService>.Instance));
        Services.AddSingleton(TestServices.BuildLifecycle(testDb, k8s.Object));
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs("nils"));
        Services.AddScoped<CurrentActor>();
    }

    public new void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs(string name) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test"))));
    }

    private void InstallKubeVirt(Guid clusterId)
    {
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = "kubevirt", ComponentType = "Manifest",
            ReleaseName = "kubevirt", Status = ComponentStatus.Installed, Namespace = "kubevirt"
        });
        db.SaveChanges();
    }

    private IRenderedComponent<VirtualMachinesTab> RenderTab() =>
        Render<VirtualMachinesTab>(p => p.Add(c => c.TenantId, tenantId).Add(c => c.EnvironmentId, envId));

    [Fact]
    public void It_opens_on_the_cluster_that_has_kubevirt_and_lists_its_vms()
    {
        InstallKubeVirt(virtualized);

        IRenderedComponent<VirtualMachinesTab> tab = RenderTab();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain("web-01"));
        tab.Find("select[aria-label=Cluster]").GetAttribute("value").Should().Be(virtualized.ToString());
        tab.Markup.Should().NotContain("KubeVirt is not installed");
        tab.Find("button[title=Start]").Should().NotBeNull("a halted VM offers Start, not Stop");
        tab.Find("button.btn-primary").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Without_kubevirt_it_says_what_to_install_and_offers_no_create()
    {
        IRenderedComponent<VirtualMachinesTab> tab = RenderTab();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain("KubeVirt is not installed on <b>a-plain</b>"));
        tab.FindAll("button").Single(b => b.TextContent.Contains("New virtual machine"))
            .HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void A_vm_with_a_published_port_shows_it_and_cannot_be_deleted_until_it_is_withdrawn()
    {
        InstallKubeVirt(virtualized);
        db.VmRoutes.Add(new VmRoute
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ClusterId = virtualized, Namespace = "vms", VmName = "web-01",
            Kind = VmRouteKind.Tcp, VmPort = 22, ExternalPort = 2222,
        });
        db.SaveChanges();

        IRenderedComponent<VirtualMachinesTab> tab = RenderTab();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain("web-01"));
        tab.Find("span[title='Published ports']").TextContent.Trim().Should().Be("1");
        tab.Find("button[title='Withdraw its published ports first']").HasAttribute("disabled").Should().BeTrue(
            "deleting the VM would leave its Service, route and gateway listener pointing at nothing");
    }

    // ───────────────────────────── Who may do what ─────────────────────────────

    private static EffectivePermissions Holding(AccessLevel level) =>
        EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel> { [TenantFeature.VirtualMachines] = level });

    private async Task<IRenderedComponent<VirtualMachinesTab>> ConfirmDeletingTheVmAsync()
    {
        InstallKubeVirt(virtualized);
        IRenderedComponent<VirtualMachinesTab> tab = RenderTab();
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("web-01"));

        await tab.InvokeAsync(() => tab.Find("button[title=Delete]").Click());
        return tab;
    }

    /// <summary>
    /// The page was drawn for someone who could delete VMs, the "Delete with its disks?" question
    /// is on the screen, and their role is lowered before they answer it. The handler asks again.
    /// </summary>
    [Fact]
    public async Task A_vm_is_not_deleted_by_someone_whose_role_was_lowered_to_Edit()
    {
        IRenderedComponent<VirtualMachinesTab> tab = await ConfirmDeletingTheVmAsync();

        await tab.InvokeAsync(() => permissions.NotifyChangedAsync(Holding(AccessLevel.Edit)));
        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click());

        toasts.Toasts.Last().Message.Should().Be(PermissionGuard.RefusalFor(TenantFeature.VirtualMachines, AccessLevel.Manage));
        k8s.Invocations.Should().NotContain(i => i.Method.Name.StartsWith("Delete"));
    }

    /// <summary>
    /// The positive control: at Manage the same click reaches the cluster and deletes the VM.
    /// </summary>
    [Fact]
    public async Task Whoever_manages_vms_deletes_one()
    {
        IRenderedComponent<VirtualMachinesTab> tab = await ConfirmDeletingTheVmAsync();

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click());

        toasts.Toasts.Last().Message.Should().Be("Deleted \"web-01\".");
        k8s.Invocations.Should().Contain(i => i.Method.Name.StartsWith("Delete"));
    }

    [Fact]
    public void The_console_and_power_buttons_are_offered_only_to_whoever_may_operate_a_vm()
    {
        InstallKubeVirt(virtualized);
        permissions.NotifyChangedAsync(Holding(AccessLevel.View)).GetAwaiter().GetResult();

        IRenderedComponent<VirtualMachinesTab> viewer = RenderTab();
        viewer.WaitForAssertion(() => viewer.Markup.Should().Contain("web-01"));

        viewer.FindAll("button[title='Start the VM to see its screen']").Should().BeEmpty(
            "the console's websocket refuses below Edit, so the button could only ever fail");
        viewer.FindAll("button[title=Start]").Should().BeEmpty();
        viewer.FindAll("button").Should().NotContain(b => b.TextContent.Contains("New virtual machine"));

        permissions.NotifyChangedAsync(Holding(AccessLevel.Edit)).GetAwaiter().GetResult();

        IRenderedComponent<VirtualMachinesTab> operatorView = RenderTab();
        operatorView.WaitForAssertion(() => operatorView.Markup.Should().Contain("web-01"));

        operatorView.FindAll("button[title='Start the VM to see its screen']").Should().ContainSingle();
        operatorView.FindAll("button[title=Start]").Should().ContainSingle();
        operatorView.FindAll("button").Should().NotContain(b => b.TextContent.Contains("New virtual machine"),
            "creating a VM is the top level");
    }

    [Fact]
    public void Mounted_without_a_tenant_it_says_so_instead_of_blaming_the_cluster()
    {
        IRenderedComponent<VirtualMachinesTab> tab = Render<VirtualMachinesTab>(p => p.Add(c => c.TenantId, Guid.Empty));

        tab.Markup.Should().Contain("wiring mistake");
    }
}
