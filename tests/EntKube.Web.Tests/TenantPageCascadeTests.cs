using System.Text.RegularExpressions;
using Bunit;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace EntKube.Web.Tests;

/// <summary>
/// How the tenant page hands what a person may do down to the sections it shows.
///
/// <para>Every section that guards its writes takes the permissions as a cascading value. Blazor
/// cannot tell that a class it does not know has not changed, so an ordinary cascade would hand the
/// same permissions down again every time the tenant page re-renders — every click in the tree —
/// and every section that reloads its data when its parameters are set would reload, throwing away
/// whatever the person was editing. The page's permissions only change when the tenant does, so the
/// cascade is fixed, and keyed on the permissions themselves: a new tenant brings new permissions, a
/// new key, and a freshly built pane.</para>
/// </summary>
public class TenantPageCascadeTests : BunitContext
{
    [Fact]
    public void The_tenant_page_hands_its_permissions_down_once_per_tenant()
    {
        string source = File.ReadAllText(Path.Combine(
            WriteGuardSource.RepoRoot(), "src/EntKube.Web/Components/Pages/Tenants/TenantExplorer.razor"));

        Regex.IsMatch(source, """<CascadingValue\s+Value="permissions"\s+IsFixed="true"\s+@key="permissions"\s*>""")
            .Should().BeTrue("the sections must not be handed their permissions again on every render of the tree");
    }

    [Fact]
    public void A_fixed_cascade_does_not_set_a_sections_parameters_again_when_the_page_re_renders()
    {
        // The same arrangement as the tenant page, in miniature: a page that re-renders, a fixed
        // cascade keyed on the permissions, and a section that counts how often its parameters
        // are set — which is how often it would reload.
        Counting.Sets = 0;
        EffectivePermissions permissions = EffectivePermissions.Everything;

        IRenderedComponent<Page> page = Render<Page>(p => p.Add(c => c.Permissions, permissions));
        page.Render(p => p.Add(c => c.Permissions, permissions));
        page.Render(p => p.Add(c => c.Permissions, permissions));

        Counting.Sets.Should().Be(1, "the page re-rendered twice with the same permissions");
        page.FindComponent<Counting>().Instance.Permissions.Should().BeSameAs(permissions);
    }

    [Fact]
    public void New_permissions_rebuild_the_section_with_them()
    {
        Counting.Sets = 0;
        EffectivePermissions first = EffectivePermissions.Everything;
        EffectivePermissions second = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Databases] = AccessLevel.View,
        });

        IRenderedComponent<Page> page = Render<Page>(p => p.Add(c => c.Permissions, first));
        page.Render(p => p.Add(c => c.Permissions, second));

        page.FindComponent<Counting>().Instance.Permissions.Should().BeSameAs(second,
            "another tenant's permissions must reach the section, not the first tenant's");
    }

    /// <summary>The tenant page's cascade, as TenantExplorer writes it.</summary>
    private sealed class Page : ComponentBase
    {
        [Parameter] public EffectivePermissions Permissions { get; set; } = EffectivePermissions.Nothing;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<EffectivePermissions>>(0);
            builder.AddComponentParameter(1, "Value", Permissions);
            builder.AddComponentParameter(2, "IsFixed", true);
            builder.SetKey(Permissions);
            builder.AddComponentParameter(3, "ChildContent", (RenderFragment)(b =>
            {
                b.OpenComponent<Counting>(0);
                b.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    /// <summary>A section that reloads whenever its parameters are set.</summary>
    private sealed class Counting : ComponentBase
    {
        public static int Sets;

        [CascadingParameter] public EffectivePermissions? Permissions { get; set; }

        protected override void OnParametersSet()
        {
            Sets++;
        }
    }
}
