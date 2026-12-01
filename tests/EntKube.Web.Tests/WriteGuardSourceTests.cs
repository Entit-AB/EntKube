using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The reading every area's write-guard test relies on, tried on small components written to
/// slip a write past it in each way one could. If the reading is wrong, every area test built on it
/// passes for the wrong reason — so it is held to catching each of these.
/// </summary>
public class WriteGuardSourceTests
{
    private static readonly HashSet<string> NoExemptions = [];

    private const string Head = """
        @inject DatabaseService Databases
        @inject ToastService Toasts

        """;

    private static IReadOnlyList<string> Unguarded(string source, params string[] notWrites) =>
        WriteGuardSource.UnguardedWritesIn("Test.razor", Head + source, notWrites.ToHashSet());

    [Fact]
    public void A_handler_that_writes_without_asking_is_found()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="DropAsync">Drop</button>
            @code {
                private async Task DropAsync()
                {
                    await Databases.DeleteDatabaseAsync(id);
                }
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("DropAsync").And.Contain("markup");
    }

    [Fact]
    public void A_handler_that_asks_first_is_not()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="DropAsync">Drop</button>
            @code {
                private async Task DropAsync()
                {
                    if (PermissionGuard.Refuses(Permissions, TenantFeature.Databases, AccessLevel.Manage, Toasts))
                    {
                        return;
                    }

                    await Databases.DeleteDatabaseAsync(id);
                }
            }
            """);

        problems.Should().BeEmpty();
    }

    [Fact]
    public void Asking_after_the_write_is_no_guard()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="DropAsync">Drop</button>
            @code {
                private async Task DropAsync()
                {
                    await Databases.DeleteDatabaseAsync(id);

                    if (PermissionGuard.Refuses(Permissions, TenantFeature.Databases, AccessLevel.Manage, Toasts))
                    {
                        return;
                    }
                }
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("DropAsync");
    }

    [Fact]
    public void A_helper_reached_only_through_a_guarded_handler_is_covered_by_it()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="DropAsync">Drop</button>
            @code {
                private async Task DropAsync()
                {
                    if (PermissionGuard.Refuses(Permissions, TenantFeature.Databases, AccessLevel.Manage, Toasts))
                    {
                        return;
                    }

                    await DoDropAsync();
                }

                private async Task DoDropAsync()
                {
                    await Databases.DeleteDatabaseAsync(id);
                }
            }
            """);

        problems.Should().BeEmpty();
    }

    [Fact]
    public void A_helper_the_markup_also_reaches_is_not()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="DropAsync">Drop</button>
            <button @onclick="() => DoDropAsync()">Drop quietly</button>
            @code {
                private async Task DropAsync()
                {
                    if (PermissionGuard.Refuses(Permissions, TenantFeature.Databases, AccessLevel.Manage, Toasts))
                    {
                        return;
                    }

                    await DoDropAsync();
                }

                private async Task DoDropAsync()
                {
                    await Databases.DeleteDatabaseAsync(id);
                }
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("DoDropAsync").And.Contain("markup");
    }

    [Fact]
    public void A_write_straight_from_the_markup_is_found()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="() => Databases.RestartClusterAsync(id)">Restart</button>
            @code {
                private Guid id;
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("Databases.RestartClusterAsync").And.Contain("outside any method");
    }

    [Fact]
    public void A_write_from_a_render_fragment_property_is_found()
    {
        IReadOnlyList<string> problems = Unguarded("""
            @code {
                private RenderFragment Row => @<button @onclick="() => Databases.RestartClusterAsync(id)">Restart</button>;
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("RestartClusterAsync");
    }

    [Fact]
    public void Saving_through_a_database_context_is_a_write()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="RenameAsync">Rename</button>
            @code {
                [Inject] private IDbContextFactory<ApplicationDbContext> Factory { get; set; } = null!;

                private async Task RenameAsync()
                {
                    await using ApplicationDbContext db = await Factory.CreateDbContextAsync();
                    db.Apps.First().Name = "x";
                    await db.SaveChangesAsync();
                }
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("RenameAsync");
    }

    [Fact]
    public void Braces_and_calls_inside_strings_and_comments_are_not_code()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <p>Don't { worry</p>
            @code {
                // Databases.DeleteDatabaseAsync(id) is what the button below would do }
                private string Help = "call Databases.DeleteDatabaseAsync( } to drop";

                private async Task LookAsync()
                {
                    string shown = $"{(open ? "{" : "}")} {Databases.Name}";
                    await Databases.GetDatabasesAsync(id);
                }
            }
            """);

        problems.Should().BeEmpty();
    }

    [Fact]
    public void A_listed_exemption_takes_a_method_out()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="CheckAsync">Check</button>
            @code {
                private async Task CheckAsync()
                {
                    await Databases.TestConnectionAsync(id);
                }
            }
            """, "CheckAsync");

        problems.Should().BeEmpty();
    }

    [Fact]
    public void The_guard_found_is_the_permission_and_level_asked_for()
    {
        string source = Head + """
            @code {
                private async Task ScaleAsync()
                {
                    if (IsPortalView ? !CanOperate : PermissionGuard.Refuses(Permissions, TenantFeature.Deployments, AccessLevel.Edit, Toasts))
                    {
                        return;
                    }

                    await Databases.ScaleClusterAsync(id, 3);
                }
            }
            """;

        WriteGuardSource.Method scale = WriteGuardSource.Methods(source).Single(m => m.Name == "ScaleAsync");
        HashSet<string> writing = [.. WriteGuardSource.WritingMethods(source, NoExemptions)];

        WriteGuardSource.GuardsBeforeFirstWrite(scale, WriteGuardSource.InjectedNames(source), writing)
            .Should().Equal((TenantFeature.Deployments, AccessLevel.Edit));
    }

    [Fact]
    public void Expression_bodied_handlers_are_read_too()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="RestartAsync">Restart</button>
            @code {
                private Task RestartAsync() => Databases.RestartClusterAsync(id);
            }
            """);

        problems.Should().ContainSingle().Which.Should().Contain("RestartAsync");
    }

    [Fact]
    public void Opening_a_database_context_to_read_is_not_a_write()
    {
        IReadOnlyList<string> problems = Unguarded("""
            <button @onclick="LoadAsync">Load</button>
            @code {
                [Inject] private IDbContextFactory<ApplicationDbContext> Factory { get; set; } = null!;

                private async Task LoadAsync()
                {
                    await using ApplicationDbContext db = await Factory.CreateDbContextAsync();
                    apps = await db.Apps.ToListAsync();
                }
            }
            """);

        problems.Should().BeEmpty();
    }

    [Fact]
    public void A_service_handed_in_as_a_parameter_writes_too()
    {
        IReadOnlyList<string> problems = WriteGuardSource.UnguardedWritesIn("Test.razor", """
            <button @onclick="SilenceAsync">Silence</button>
            @code {
                [Parameter] public PrometheusService Prometheus { get; set; } = null!;

                private async Task SilenceAsync()
                {
                    await Prometheus.CreateSilenceAsync(tenantId, clusterId, matchers);
                }
            }
            """, NoExemptions);

        problems.Should().ContainSingle().Which.Should().Contain("SilenceAsync");
    }
}
