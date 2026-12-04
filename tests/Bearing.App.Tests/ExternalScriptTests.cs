using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Bearing.App.Settings;
using Bearing.App.ViewModels;
using Bearing.App.Workspace;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// `bearing file.sql`: a script from outside any project opens in the one on screen, stays where it is on
/// disk, runs against that project's connections — and can be copied into the project, or moved with its
/// tab to the project it is really for.
/// </summary>
public class ExternalScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-external", Guid.NewGuid().ToString("N"));

    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { } }

    private string Dir(string name) => Path.Combine(_root, name);

    private string Outside(string name, string text)
    {
        var path = Path.Combine(_root, "elsewhere", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private ShellViewModel NewVm(FakeProvider? provider = null) => new(
        provider ?? new FakeProvider(),
        new JsonProjectStore(),
        new JsonSessionStore(),
        new SqliteQueryLog(Path.Combine(_root, "log.sqlite")),
        new FileRecentProjects(Path.Combine(_root, "recent.json")),
        new FakeSecretStore(),
        settings: SettingsService.InMemory(new AppSettings { AutosaveMode = AutosaveMode.Off }));

    private static async Task<ConnectionInfo> SeedAsync(ShellViewModel vm, string dir, string name)
    {
        await vm.OpenProjectAsync(dir);
        var conn = new ConnectionInfo { Id = Guid.NewGuid(), Name = name, ProviderId = "postgres", Database = "app" };
        await vm.Connections.AddOrUpdateConnectionAsync(conn, "pw");
        foreach (var tab in vm.Workspace.Tabs) vm.Connections.SetTabConnection(tab, conn.Id);
        return conn;
    }

    // ---- opening ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_outside_file_opens_in_the_current_project_where_it_is_and_on_its_connection()
    {
        var vm = NewVm();
        var conn = await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 42");

        await vm.OpenScriptFilesAsync([file]);

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(file, tab.ScriptPath);                       // not copied anywhere
        Assert.Equal("select 42", tab.Text);
        Assert.False(tab.IsScratch);
        Assert.Equal(Path.GetFullPath(Dir("a")), tab.ProjectDirectory);
        Assert.Equal(conn.Id, tab.ConnectionId);                  // runs in the project's context
        Assert.True(vm.IsOutsideProject(tab));
        Assert.Contains("runs against 'a'", vm.StatusText);
        Assert.False(File.Exists(Path.Combine(Dir("a"), "scripts", "report.sql")));
    }

    [Fact]
    public async Task Opening_a_file_that_is_already_open_brings_its_tab_forward_instead_of_a_second_one()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 1");

        await vm.OpenScriptFilesAsync([file]);
        var first = vm.Workspace.SelectedTab!;
        vm.Workspace.NewTab();
        await vm.OpenScriptFilesAsync([Path.Combine(Path.GetDirectoryName(file)!, ".", "report.sql")]);

        Assert.Same(first, vm.Workspace.SelectedTab);
        Assert.Single(vm.Workspace.AllTabs, t => t.ScriptPath == file);
    }

    [Fact]
    public async Task A_file_open_in_a_parked_project_brings_that_project_back()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var tab = vm.Workspace.SelectedTab!;
        await SeedAsync(vm, Dir("b"), "b");

        await vm.OpenScriptFilesAsync([file]);

        Assert.Equal(Path.GetFullPath(Dir("a")), vm.ProjectDirectory);
        Assert.Same(tab, vm.Workspace.SelectedTab);
    }

    [Fact]
    public async Task A_missing_file_opens_nothing_and_says_so()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var before = vm.Workspace.Tabs.Count;

        await vm.OpenScriptFilesAsync([Path.Combine(_root, "nope.sql")]);

        Assert.Equal(before, vm.Workspace.Tabs.Count);
        Assert.Contains("no such file", vm.StatusText);
    }

    // ---- opening on a named connection (`--connection`, `--database`) ---------------------------------

    private static async Task<ConnectionInfo> AddAsync(ShellViewModel vm, string name, string database = "app")
    {
        var conn = new ConnectionInfo { Id = Guid.NewGuid(), Name = name, ProviderId = "postgres", Database = database };
        await vm.Connections.AddOrUpdateConnectionAsync(conn, "pw");
        return conn;
    }

    private static string Hint(string file, string project, string target = "", string note = "")
        => $"Opened {Path.GetFileName(file)} from {Path.GetDirectoryName(file)} — it runs against '{project}'{target}."
           + $"{note} Its tab menu copies it into this project or moves it to another.";

    /// <summary>`bearing a.sql` with no options is exactly what it was before the options existed: the project's
    /// default connection, and the same status line, word for word.</summary>
    [Fact]
    public async Task Without_options_opening_is_unchanged()
    {
        var vm = NewVm();
        var a = await SeedAsync(vm, Dir("a"), "a");
        await AddAsync(vm, "reporting", database: "warehouse");
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file]));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(a.Id, tab.ConnectionId);
        Assert.Equal("app", tab.DatabaseName);
        Assert.Equal(Hint(file, "a"), vm.StatusText);
    }

    [Fact]
    public async Task A_named_connection_is_set_on_each_new_tab_by_name_without_connecting()
    {
        var provider = new FakeProvider();
        var vm = NewVm(provider);
        var a = await SeedAsync(vm, Dir("a"), "a");
        var reporting = await AddAsync(vm, "Reporting", database: "warehouse");
        var one = Outside("one.sql", "select 1");
        var two = Outside("two.sql", "select 2");
        var factoriesBefore = provider.FactoriesCreated;

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([one, two], "reporting"));   // case is ignored

        var tabs = vm.Workspace.Tabs.Where(t => t.ScriptPath == one || t.ScriptPath == two).ToList();
        Assert.Equal(2, tabs.Count);
        Assert.All(tabs, t => Assert.Equal(reporting.Id, t.ConnectionId));
        Assert.All(tabs, t => Assert.Equal("warehouse", t.DatabaseName));   // the connection's own database
        Assert.NotEqual(a.Id, reporting.Id);
        Assert.Equal(factoriesBefore, provider.FactoriesCreated);            // assigned, never connected
        // The per-file hint is kept, and names what was set.
        Assert.Equal(Hint(two, "a", " on Reporting › warehouse"), vm.StatusText);
    }

    [Fact]
    public async Task A_named_database_is_set_and_said_to_be_unchecked()
    {
        var provider = new FakeProvider();
        var vm = NewVm(provider);
        await SeedAsync(vm, Dir("a"), "a");
        var reporting = await AddAsync(vm, "reporting");
        var file = Outside("one.sql", "select 1");
        var factoriesBefore = provider.FactoriesCreated;

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], "reporting", "analytics"));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(reporting.Id, tab.ConnectionId);
        Assert.Equal("analytics", tab.DatabaseName);
        Assert.Equal(factoriesBefore, provider.FactoriesCreated);
        Assert.Equal(Hint(file, "a", " on reporting › analytics", " The database is checked when the tab first runs."),
                     vm.StatusText);
    }

    /// <summary>`--database` alone goes on the connection the tab gets anyway — the project's default.</summary>
    [Fact]
    public async Task A_database_alone_is_set_on_the_projects_default_connection()
    {
        var provider = new FakeProvider();
        var vm = NewVm(provider);
        var a = await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("one.sql", "select 1");
        var factoriesBefore = provider.FactoriesCreated;

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], null, "staging"));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(a.Id, tab.ConnectionId);
        Assert.Equal("staging", tab.DatabaseName);
        Assert.Equal(factoriesBefore, provider.FactoriesCreated);
        Assert.Equal(Hint(file, "a", " on a › staging", " The database is checked when the tab first runs."),
                     vm.StatusText);
    }

    [Fact]
    public async Task A_database_alone_with_no_connection_to_go_on_still_opens_the_script_and_says_so()
    {
        var vm = NewVm();
        await vm.OpenProjectAsync(Dir("empty"));   // a project with no connections, so no default
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], null, "staging"));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(file, tab.ScriptPath);
        Assert.Null(tab.ConnectionId);
        Assert.NotEqual("staging", tab.DatabaseName);
        Assert.Contains("database staging was not set: the tab has no connection to apply it to", vm.StatusText);
    }

    [Fact]
    public async Task An_unknown_name_still_opens_the_script_and_says_why_the_tab_was_not_set()
    {
        var vm = NewVm();
        var a = await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], "nope", "db"));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(file, tab.ScriptPath);
        Assert.Equal(a.Id, tab.ConnectionId);                      // what any new tab gets, not "nope"
        Assert.NotEqual("db", tab.DatabaseName);                   // asked for on "nope", not on the default
        Assert.Equal(Hint(file, "a", ", but its connection was not set: there is no connection called 'nope' in 'a'"),
                     vm.StatusText);
    }

    [Fact]
    public async Task Two_connections_with_the_name_are_an_ambiguity_never_a_pick()
    {
        var vm = NewVm();
        var a = await SeedAsync(vm, Dir("a"), "a");
        var first = await AddAsync(vm, "prod");
        var second = await AddAsync(vm, "PROD");
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], "prod"));

        var tab = vm.Workspace.SelectedTab!;
        Assert.Equal(file, tab.ScriptPath);
        Assert.NotEqual(first.Id, tab.ConnectionId);
        Assert.NotEqual(second.Id, tab.ConnectionId);
        Assert.Equal(a.Id, tab.ConnectionId);
        Assert.Contains("'prod' matches more than one connection in 'a'", vm.StatusText);
    }

    /// <summary>Only connections of the project the scripts open in: another open project's of that name is
    /// not this one's.</summary>
    [Fact]
    public async Task The_name_is_looked_up_in_the_project_on_screen_only()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        await AddAsync(vm, "elsewhere");
        var a = await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], "elsewhere"));

        Assert.Equal(a.Id, vm.Workspace.SelectedTab!.ConnectionId);
        Assert.Contains("no connection called 'elsewhere' in 'a'", vm.StatusText);
    }

    [Fact]
    public async Task A_script_already_open_keeps_its_tab_and_its_connection()
    {
        var vm = NewVm();
        var a = await SeedAsync(vm, Dir("a"), "a");
        await AddAsync(vm, "reporting");
        var file = Outside("one.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var tab = vm.Workspace.SelectedTab!;

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([file], "reporting"));

        Assert.Same(tab, vm.Workspace.SelectedTab);
        Assert.Equal(a.Id, tab.ConnectionId);
        Assert.Equal("one.sql is already open. Its tab kept its connection.", vm.StatusText);
    }

    /// <summary>
    /// A later file already open in another project brings that project on screen part-way through. The tab
    /// opened before it belongs to the first project and gets that project's connection of the name — never
    /// the id of the one now on screen. Found by review.
    /// </summary>
    [Fact]
    public async Task Each_new_tab_takes_the_connection_of_its_own_project_when_the_project_changes_mid_request()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        var prodB = await AddAsync(vm, "prod");
        var parked = Outside("parked.sql", "select 1");
        await vm.OpenScriptFilesAsync([parked]);
        await SeedAsync(vm, Dir("a"), "a");
        var prodA = await AddAsync(vm, "prod");
        var fresh = Outside("fresh.sql", "select 2");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([fresh, parked], "prod"));

        Assert.Equal(Path.GetFullPath(Dir("b")), vm.ProjectDirectory);          // the parked file's project came back
        var freshTab = vm.Workspace.AllTabs.Single(t => t.ScriptPath == fresh);
        Assert.Equal(Path.GetFullPath(Dir("a")), freshTab.ProjectDirectory);
        Assert.Equal(prodA.Id, freshTab.ConnectionId);
        Assert.NotEqual(prodB.Id, freshTab.ConnectionId);
        Assert.Equal("parked.sql is already open. Its tab kept its connection.", vm.StatusText);
    }

    /// <summary>Each file's line replaces the one before, so with options a file that could not be opened is
    /// still named on the last line. Found by review.</summary>
    [Fact]
    public async Task A_file_that_could_not_be_opened_is_still_named_after_the_connection_is_set()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        await AddAsync(vm, "reporting");
        var file = Outside("one.sql", "select 1");
        var missing = Path.Combine(_root, "missing.sql");

        await vm.OpenScriptFilesAsync(new ScriptOpenRequest([missing, file], "reporting"));

        Assert.Equal(Hint(file, "a", " on reporting › app") + $" Could not open {missing}: no such file.", vm.StatusText);
    }

    [Fact]
    public async Task A_malformed_launch_request_opens_the_script_and_says_why_nothing_was_set()
    {
        var vm = NewVm();
        var a = await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("one.sql", "select 1");

        await vm.OpenScriptFilesAsync(StartupScripts.Request([file, "--database", ""]));

        Assert.Equal(file, vm.Workspace.SelectedTab!.ScriptPath);
        Assert.Equal(a.Id, vm.Workspace.SelectedTab!.ConnectionId);
        Assert.Contains("no connection or database was set: --database was given without a value", vm.StatusText);
    }

    /// <summary>The tab comes back after a restart, at its own path rather than a `../..` walk from the
    /// project that would break the moment either folder moved.</summary>
    [Fact]
    public async Task An_outside_file_survives_a_restart_by_its_absolute_path()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        vm.SaveWorkspace();

        var session = await new JsonSessionStore().LoadAsync(Path.GetFullPath(Dir("a")), default);
        Assert.Contains(session!.OpenEditors, e => e.ScriptPath == file);

        var again = NewVm();
        await again.OpenProjectAsync(Dir("a"));
        Assert.Contains(again.Workspace.Tabs, t => t.ScriptPath == file);
    }

    [Fact]
    public void A_project_script_stays_relative_in_the_session_and_an_outside_one_is_absolute()
    {
        var project = Path.Combine(_root, "p");
        Assert.Equal(Path.Combine("scripts", "a.sql"),
            ShellViewModel.SessionPath(project, Path.Combine(project, "scripts", "a.sql")));
        Assert.Equal(Path.Combine(_root, "x.sql"), ShellViewModel.SessionPath(project, Path.Combine(_root, "x.sql")));
    }

    // ---- copying into the project ----------------------------------------------------------------

    [Fact]
    public async Task Copying_into_the_project_writes_the_buffer_there_and_leaves_the_original_alone()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var tab = vm.Workspace.SelectedTab!;
        tab.Text = "select 1 -- edited";

        var copy = await vm.CopyTabIntoProjectAsync(tab);

        Assert.Equal(Path.Combine(Path.GetFullPath(Dir("a")), "scripts", "report.sql"), copy);
        Assert.Equal("select 1 -- edited", File.ReadAllText(copy!));
        Assert.Equal("select 1", File.ReadAllText(file));          // the original is untouched
        Assert.Equal(copy, tab.ScriptPath);                          // and the tab edits the copy now
        Assert.False(tab.IsModified);
        Assert.False(vm.IsOutsideProject(tab));
    }

    [Fact]
    public async Task A_copy_never_overwrites_a_script_already_in_the_project()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("a"), "a");
        var existing = Path.Combine(Path.GetFullPath(Dir("a")), "scripts", "report.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllText(existing, "-- the project's own");
        await vm.OpenScriptFilesAsync([Outside("report.sql", "select 1")]);

        var copy = await vm.CopyTabIntoProjectAsync(vm.Workspace.SelectedTab!);

        Assert.Equal("report (2).sql", Path.GetFileName(copy));
        Assert.Equal("-- the project's own", File.ReadAllText(existing));
    }

    [Fact]
    public void Free_names_count_up_from_two()
    {
        Assert.Equal("a.sql", ExternalScripts.FreeName("a.sql", _ => false));
        Assert.Equal("a (3).sql", ExternalScripts.FreeName("a.sql", n => n is "a.sql" or "a (2).sql"));
    }

    // ---- moving to another project ---------------------------------------------------------------

    [Fact]
    public async Task Moving_a_tab_takes_it_to_the_other_project_on_that_projects_connection()
    {
        var provider = new FakeProvider();
        var vm = NewVm(provider);
        var b = await SeedAsync(vm, Dir("b"), "b");
        await SeedAsync(vm, Dir("a"), "a");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var tab = vm.Workspace.SelectedTab!;
        await vm.Execution.ExecuteAsync("select 1");
        Assert.NotEmpty(tab.Results);
        tab.Text = "select 1 -- typed before the move";

        Assert.True(await vm.MoveTabToProjectAsync(tab, Dir("b")));

        Assert.Equal(Path.GetFullPath(Dir("b")), vm.ProjectDirectory);
        Assert.Same(tab, vm.Workspace.SelectedTab);
        Assert.Equal(Path.GetFullPath(Dir("b")), tab.ProjectDirectory);
        Assert.Equal(b.Id, tab.ConnectionId);
        Assert.Empty(tab.Results);                                    // they were the other server's
        Assert.Equal("select 1 -- typed before the move", tab.Text);  // the buffer travels
        Assert.Equal(file, tab.ScriptPath);                           // the file does not

        // Project a no longer holds it, and will not bring it back from its session either.
        await vm.OpenProjectAsync(Dir("a"));
        Assert.DoesNotContain(tab, vm.Workspace.Tabs);
        var aSession = await new JsonSessionStore().LoadAsync(Path.GetFullPath(Dir("a")), default);
        Assert.DoesNotContain(aSession!.OpenEditors, e => e.ScriptPath == file);
    }

    /// <summary>Inline results came from the old project's connection: a moved tab must not keep them, or
    /// saving, paging or counting in one would run against the new project's connection.</summary>
    [Fact]
    public async Task Moving_a_tab_drops_its_inline_results_with_its_pane_results()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        await SeedAsync(vm, Dir("a"), "a");
        await vm.OpenScriptFilesAsync([Outside("report.sql", "select 1")]);
        var tab = vm.Workspace.SelectedTab!;
        var all = new Bearing.App.Results.RunScope("select 1", [8], 0, 8, IsWholeBuffer: true);
        tab.ApplyInlineRun(all, [new InlineResultZone(8, Array.Empty<ResultSetViewModel>(), null)]);

        Assert.True(await vm.MoveTabToProjectAsync(tab, Dir("b")));

        Assert.Empty(tab.Results);
        Assert.Empty(tab.InlineZones);
    }

    [Fact]
    public async Task A_tab_with_a_query_running_does_not_move()
    {
        var gated = new GatedExecutor();
        var vm = NewVm(new FakeProvider { Executor = gated });
        await SeedAsync(vm, Dir("b"), "b");
        await SeedAsync(vm, Dir("a"), "a");
        await vm.OpenScriptFilesAsync([Outside("report.sql", "select 1")]);
        var tab = vm.Workspace.SelectedTab!;

        var run = vm.Execution.ExecuteAsync("select pg_sleep(30)");
        await WaitUntil(() => gated.Started == 1);

        Assert.False(await vm.MoveTabToProjectAsync(tab, Dir("b")));
        Assert.Equal(Path.GetFullPath(Dir("a")), vm.ProjectDirectory);
        Assert.Contains(tab, vm.Workspace.Tabs);
        Assert.Contains("still running", vm.StatusText);

        gated.Release("select pg_sleep(30)");
        await run;
    }

    [Fact]
    public async Task Moving_onto_a_tab_that_already_shows_the_file_keeps_that_tab_with_the_edits()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var inB = vm.Workspace.SelectedTab!;
        await SeedAsync(vm, Dir("a"), "a");
        // Opening it again would just switch back to b, so put a second tab on it in a by hand.
        var inA = vm.Workspace.NewTab("select 1", file);
        inA.Text = "select 1 -- edited in a";

        Assert.True(await vm.MoveTabToProjectAsync(inA, Dir("b")));

        Assert.Same(inB, vm.Workspace.SelectedTab);
        Assert.Single(vm.Workspace.AllTabs, t => t.ScriptPath == file);
        Assert.Equal("select 1 -- edited in a", inB.Text);
    }

    /// <summary>The kept tab's text is replaced by the moved tab's, so its inline results no longer hang under
    /// what they described.</summary>
    [Fact]
    public async Task Moving_edits_onto_a_tab_drops_that_tabs_inline_results()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var inB = vm.Workspace.SelectedTab!;
        var all = new Bearing.App.Results.RunScope("select 1", [8], 0, 8, IsWholeBuffer: true);
        inB.ApplyInlineRun(all, [new InlineResultZone(8, Array.Empty<ResultSetViewModel>(), null)]);
        await SeedAsync(vm, Dir("a"), "a");
        var inA = vm.Workspace.NewTab("select 1", file);
        inA.Text = "select 1 -- edited in a";

        Assert.True(await vm.MoveTabToProjectAsync(inA, Dir("b")));

        Assert.Same(inB, vm.Workspace.SelectedTab);
        Assert.Empty(inB.InlineZones);
    }

    // ---- moving, and the server cursors its results hold (spec 2026-12-03-close-search-cursors, D4) --------

    /// <summary>The move drops the tab (the target already shows the file): the move is over, so the dropped tab is
    /// no longer in transit and its result's cursor is released at once — not at some later sweep, and not when the
    /// garbage collector gets round to it.</summary>
    [Fact]
    public async Task Moving_onto_a_tab_that_already_shows_the_file_releases_the_dropped_tabs_cursor_at_once()
    {
        var (vm, inA, inB, executor) = await CursorOnAMovingTabAsync();
        var result = inA.LastResult!;

        Assert.True(await vm.MoveTabToProjectAsync(inA, Dir("b")));
        await vm.Context.Continuations.WhenReleased();

        Assert.Same(inB, vm.Workspace.SelectedTab);
        Assert.Empty(vm.Context.InTransit);
        Assert.Equal(["r1t1"], executor.Released);
        Assert.Null(result.Continuation);
    }

    /// <summary>A target that cannot be opened (a file stands where its folder would be): the tab is put back, its
    /// move is over, and its result still pages on the cursor it had — nothing was released.</summary>
    [Fact]
    public async Task A_move_that_fails_leaves_nothing_in_transit_and_the_tab_still_pages()
    {
        var (vm, inA, _, executor) = await CursorOnAMovingTabAsync();
        var result = inA.LastResult!;
        var notAProject = Path.Combine(_root, "not-a-project");
        File.WriteAllText(notAProject, "a file where the project folder would be");

        Assert.False(await vm.MoveTabToProjectAsync(inA, notAProject));
        await vm.Context.Continuations.WhenReleased();

        Assert.Empty(vm.Context.InTransit);
        Assert.Contains(inA, vm.Workspace.Tabs);
        Assert.Empty(executor.Released);
        await vm.Execution.LoadMoreAsync(result);
        Assert.Equal(["r1t1"], executor.Continued);
        Assert.Equal("r1t2", result.Continuation);
    }

    /// <summary>Something throws after the tab left its strip and before it is adopted: the move is still over. The
    /// tab is in no list any more, so it is not left counted as in transit, and its result's cursor is released.</summary>
    [Fact]
    public async Task A_move_that_throws_part_way_leaves_nothing_in_transit_and_releases_the_lost_tabs_cursor()
    {
        var (vm, inA, _, executor) = await CursorOnAMovingTabAsync();
        inA.Text = "select 1 -- edited in a";                 // so the move carries the text over, and commits edits
        vm.Context.CommitOpenEdits = () => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.MoveTabToProjectAsync(inA, Dir("b")));
        await vm.Context.Continuations.WhenReleased();

        Assert.Empty(vm.Context.InTransit);
        Assert.Equal(["r1t1"], executor.Released);
    }

    /// <summary>Project b shows <c>report.sql</c>; project a, on screen, has a second tab on that file whose run left a
    /// result holding a server cursor (<c>r1t1</c>), on a session still live.</summary>
    private async Task<(ShellViewModel Vm, EditorTabViewModel InA, EditorTabViewModel InB,
        ContinuationPagingTests.TokenExecutor Executor)> CursorOnAMovingTabAsync()
    {
        var executor = new ContinuationPagingTests.TokenExecutor { TotalRows = 250, TokensNameTheRun = true };
        var vm = NewVm(new FakeProvider { Executor = executor });
        await SeedAsync(vm, Dir("b"), "b");
        var file = Outside("report.sql", "select 1");
        await vm.OpenScriptFilesAsync([file]);
        var inB = vm.Workspace.SelectedTab!;
        var a = await SeedAsync(vm, Dir("a"), "a");
        var inA = vm.Workspace.NewTab("select 1", file);
        vm.Connections.SetTabConnection(inA, a.Id);
        vm.Workspace.SelectedTab = inA;
        await vm.Execution.ExecuteAsync("select 1");
        Assert.Equal("r1t1", inA.LastResult?.Continuation);

        return (vm, inA, inB, executor);
    }

    [Fact]
    public async Task Scratch_tabs_and_a_tabs_own_project_are_not_move_targets()
    {
        var vm = NewVm();
        await SeedAsync(vm, Dir("b"), "b");
        await SeedAsync(vm, Dir("a"), "a");
        var scratch = vm.Workspace.NewTab("select 1");
        await vm.OpenScriptFilesAsync([Outside("report.sql", "select 1")]);
        var named = vm.Workspace.SelectedTab!;

        Assert.Empty(vm.ProjectsToMoveTo(scratch));
        Assert.Equal([Path.GetFullPath(Dir("b"))], vm.ProjectsToMoveTo(named).Select(p => Path.GetFullPath(p.Directory)));
    }

    // ---- launch arguments ------------------------------------------------------------------------

    [Fact]
    public void Launch_arguments_name_scripts_by_extension_resolved_against_the_working_directory()
    {
        var cwd = Path.Combine(_root, "cwd");

        var scripts = StartupScripts.From(["--demo", "a.sql", "notes.txt", "sub/B.SQL"], cwd);

        Assert.Equal([Path.Combine(cwd, "a.sql"), Path.Combine(cwd, "sub", "B.SQL")], scripts);
        Assert.Empty(StartupScripts.From(null));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }
}
