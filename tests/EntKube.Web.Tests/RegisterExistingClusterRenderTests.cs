using System.Security.Claims;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// Registering a cluster that already runs, as a person does it: hand over a kubeconfig by
/// uploading or pasting it, see every context it holds, pick one, and find the rest of the form
/// already filled in from that context.
/// </summary>
public class RegisterExistingClusterRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly ToastService toasts = new();

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Data.Environment production;
    private readonly Data.Environment staging;

    private readonly CascadingValueSource<EffectivePermissions> permissions = new(EffectivePermissions.Everything, isFixed: false);

    public RegisterExistingClusterRenderTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddCascadingValue<EffectivePermissions>(_ => permissions);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        production = new Data.Environment { Id = Guid.NewGuid(), TenantId = tenantId, Name = "production" };
        staging = new Data.Environment { Id = Guid.NewGuid(), TenantId = tenantId, Name = "staging" };

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Set<Data.Environment>().AddRange(production, staging);
            db.SaveChanges();
        }

        factory = new TestDbContextFactory(connection);
        VaultService vault = new(factory, new VaultEncryptionService(TestRootKey), TestServices.NoClusterAccess);
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();

        Services.AddSingleton(new TenantService(factory, vault, new EntKube.Web.Modules.Api.CatalogApi(factory)));
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());
    }

    public new void Dispose()
    {
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "anna")], "test"))));
    }

    private IRenderedComponent<RegisterExistingCluster> RenderForm(Action<KubernetesCluster>? onRegistered = null) =>
        Render<RegisterExistingCluster>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.Environments, new List<Data.Environment> { production, staging })
            .Add(c => c.InitialEnvironmentId, production.Id)
            .Add(c => c.OnRegistered, cluster => onRegistered?.Invoke(cluster)));

    private static void Upload(IRenderedComponent<RegisterExistingCluster> form, string kubeconfig) =>
        form.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(kubeconfig, "config.yaml"));

    private static string ValueOf(IRenderedComponent<RegisterExistingCluster> form, string selector) =>
        ((IHtmlInputElement)form.Find(selector)).Value;

    [Fact]
    public void Uploading_a_kubeconfig_lists_every_context_and_fills_the_form_from_the_current_one()
    {
        IRenderedComponent<RegisterExistingCluster> form = RenderForm();

        Upload(form, KubeconfigParserTests.MultiContextKubeconfig);

        form.WaitForAssertion(() =>
        {
            // All three contexts are offered, and the one the file calls current is chosen.
            form.FindAll("input[type=radio]").Should().HaveCount(3);
            form.Markup.Should().Contain("staging").And.Contain("production");

            ValueOf(form, "#register-cluster-name").Should().Be("dev");
            ValueOf(form, "#register-cluster-api").Should().Be("https://k8s.dev.example.com:6443");
            ValueOf(form, "#register-cluster-context").Should().Be("dev");
        });
    }

    [Fact]
    public void Picking_another_context_refills_the_form_and_registers_that_context()
    {
        KubernetesCluster? handedBack = null;
        IRenderedComponent<RegisterExistingCluster> form = RenderForm(cluster => handedBack = cluster);
        Upload(form, KubeconfigParserTests.MultiContextKubeconfig);
        form.WaitForAssertion(() => form.FindAll("input[type=radio]").Should().HaveCount(3));

        // The third context is "production".
        form.FindAll("input[type=radio]")[2].Change(true);

        form.WaitForAssertion(() =>
        {
            ValueOf(form, "#register-cluster-name").Should().Be("production");
            ValueOf(form, "#register-cluster-api").Should().Be("https://k8s.prod.example.com:6443");
        });

        form.Find("button.register-cluster-submit").Click();

        form.WaitForAssertion(() =>
        {
            using ApplicationDbContext db = factory.CreateDbContext();
            KubernetesCluster saved = db.KubernetesClusters.AsNoTracking().Single();

            saved.Name.Should().Be("production");
            saved.EnvironmentId.Should().Be(production.Id);
            saved.ApiServerUrl.Should().Be("https://k8s.prod.example.com:6443");
            saved.ContextName.Should().Be("production", "the chosen context is what EntKube connects with, not the file's current one");
            saved.KubeconfigSecretId.Should().NotBeNull("the kubeconfig goes to the vault");
            handedBack?.Id.Should().Be(saved.Id);
        });
    }

    [Fact]
    public void Pasting_a_kubeconfig_lists_its_contexts_without_another_click()
    {
        IRenderedComponent<RegisterExistingCluster> form = RenderForm();

        // The editor reports a paste the way it reports any change: through its value callback.
        YamlEditor editor = form.FindComponent<YamlEditor>().Instance;
        form.InvokeAsync(() => editor.ValueChanged.InvokeAsync(KubeconfigParserTests.MultiContextKubeconfig));

        form.WaitForAssertion(() =>
        {
            form.FindAll("input[type=radio]").Should().HaveCount(3);
            ValueOf(form, "#register-cluster-api").Should().Be("https://k8s.dev.example.com:6443");
        });
    }

    [Fact]
    public void A_client_certificate_fills_in_the_day_the_kubeconfig_expires()
    {
        IRenderedComponent<RegisterExistingCluster> form = RenderForm();

        Upload(form, KubeconfigParserTests.KubeconfigWithClientCertificate(new DateTimeOffset(2031, 5, 17, 10, 30, 0, TimeSpan.Zero)));

        form.WaitForAssertion(() => ValueOf(form, "#register-cluster-expiry").Should().Be("2031-05-17"));
    }

    [Fact]
    public void Registering_is_refused_once_the_role_no_longer_allows_it()
    {
        // The page was drawn for a role that could register; by the time the button is pressed
        // the role has been lowered. Only the handler asking again stops it.
        IRenderedComponent<RegisterExistingCluster> form = RenderForm();
        Upload(form, KubeconfigParserTests.MultiContextKubeconfig);
        form.WaitForAssertion(() => form.FindAll("input[type=radio]").Should().HaveCount(3));
        IElement submit = form.Find("button.register-cluster-submit");

        permissions.NotifyChangedAsync(
            EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel> { [TenantFeature.Clusters] = AccessLevel.Edit }))
            .GetAwaiter().GetResult();
        submit.Click();

        using ApplicationDbContext db = factory.CreateDbContext();
        db.KubernetesClusters.Should().BeEmpty();
    }
}
