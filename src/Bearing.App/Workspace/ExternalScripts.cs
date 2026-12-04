using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Bearing.App.Connections;
using Bearing.App.Services;
using Bearing.App.ViewModels;
using Bearing.Persistence;

namespace Bearing.App.Workspace;

/// <summary>
/// Scripts that come from outside a project's <c>scripts</c> folder — <c>bearing file.sql</c> — and the two
/// ways of settling where one belongs: copy it into the project, or move its tab to another project.
/// <para>
/// <b>An opened file stays where it is.</b> The tab edits and saves the file at its own path and runs it
/// against the project it was opened in — the tab's <see cref="EditorTabViewModel.ProjectDirectory"/> is what
/// its connection is looked up in. Nothing is copied until the user asks, because a file that lives in some
/// other repository is usually the copy that matters.
/// </para>
/// <para>
/// A coordinator rather than more shell (§9.1): it needs the workspace, the scripts tree, the connection
/// display and the project switch, and the shell keeps one delegating member per operation.
/// </para>
/// </summary>
public sealed class ExternalScripts
{
    private readonly WorkspaceContext _ctx;
    private readonly WorkspaceViewModel _workspace;
    private readonly ScriptsViewModel _scripts;
    private readonly ConnectionsViewModel _connections;
    private readonly Func<string, Task> _openProject;

    public ExternalScripts(WorkspaceContext ctx, WorkspaceViewModel workspace, ScriptsViewModel scripts,
        ConnectionsViewModel connections, Func<string, Task> openProject)
    {
        _ctx = ctx;
        _workspace = workspace;
        _scripts = scripts;
        _connections = connections;
        _openProject = openProject;
    }

    /// <summary>
    /// Open each file in a tab of the project on screen. A file some tab already shows — in this project or
    /// a parked one — is brought forward instead of opened twice: two tabs on one file would each save over
    /// the other's edits.
    /// </summary>
    public Task OpenAsync(IReadOnlyList<string> paths) => OpenAsync(new ScriptOpenRequest(paths));

    /// <summary>
    /// <see cref="OpenAsync(IReadOnlyList{string})"/>, and when the request names a connection or a database —
    /// <c>bearing file.sql [--connection prod] [--database db]</c> — each <b>newly opened</b> tab is set to it as
    /// it opens. A connection is found by name in the project the tab opened in; a database alone applies to the
    /// connection the tab got anyway (the project's default). Without either, nothing here changes what opening
    /// did before — the same tab, the same connection, the same status lines.
    /// <para>
    /// Only assigned, through the picker's own path: nothing connects (§9.4 — a database is warmed only on a
    /// server already linked). The database is not checked, because listing them would mean connecting; the
    /// first run reports one that does not exist, and the status line says it was not checked.
    /// </para>
    /// <para>
    /// A name that resolves to nothing, or to more than one connection, or a database with no connection to go
    /// on, still opens the script — on whatever a new tab gets — and its status line says what was asked for and
    /// why it was not set. A file already open keeps its tab and that tab's connection: it may hold a transaction
    /// or edits, and switching under them is the picker's call, with its guards.
    /// </para>
    /// </summary>
    public async Task OpenAsync(ScriptOpenRequest request)
    {
        var setsTarget = request.Connection is not null || request.Database is not null || request.Problem is not null;
        var failures = new List<string>();
        string? last = null;

        void Say(string message)
        {
            _ctx.SetStatus(message);
            last = message;
        }

        void Fail(string message)
        {
            Say(message);
            failures.Add(message);
        }

        foreach (var raw in request.Paths)
        {
            string path;
            try { path = Path.GetFullPath(raw); }
            catch { Fail($"Could not open '{raw}': not a usable path."); continue; }

            if (!_ctx.ScriptStore.FileExists(path)) { Fail($"Could not open {path}: no such file."); continue; }

            if (_workspace.AllTabs.FirstOrDefault(t => SamePath(t.ScriptPath, path)) is { } open)
            {
                if (open.ProjectDirectory is { } home && !SamePath(home, _ctx.Project?.Directory))
                    await _openProject(home);
                _workspace.SelectedTab = open;
                Say($"{Path.GetFileName(path)} is already open." + (setsTarget ? " Its tab kept its connection." : ""));
                continue;
            }

            try { await _workspace.OpenScriptInNewTabAsync(path); }
            catch (Exception ex) { Fail($"Could not open {Path.GetFileName(path)}: {ex.Message}"); continue; }

            // Set now, while the project on screen is still the one this tab opened in: a later file already open
            // elsewhere brings that project forward, and its connection of the same name is not this tab's.
            var (target, note) = setsTarget && _workspace.SelectedTab is { } tab && SamePath(tab.ScriptPath, path)
                ? Assign(tab, request)
                : ("", "");

            if (_ctx.Project is { } project && !IsInProjectScripts(path, project.ScriptsDirectory))
                Say($"Opened {Path.GetFileName(path)} from {Path.GetDirectoryName(path)} — it runs against "
                    + $"'{project.Manifest.Name}'{target}.{note} Its tab menu copies it into this project or moves it "
                    + "to another.");
            else if (setsTarget)
                Say($"Opened {Path.GetFileName(path)}{target}.{note}");
        }

        // Each file's line replaces the one before it. Without a target that is how opening always behaved; with
        // one, a file that could not be opened is still named on the last line rather than lost under it.
        if (setsTarget && last is not null && failures.Where(f => f != last).ToList() is { Count: > 0 } hidden)
            _ctx.SetStatus(string.Join(" ", [last, .. hidden]));
    }

    /// <summary>
    /// Set the request's connection and database on a tab just opened, and say how in two parts for the status
    /// line: what follows "it runs against 'project'" (<c> on prod › db</c>, or <c>, but …</c>), and a sentence
    /// after it, or empty.
    /// </summary>
    private (string Target, string Note) Assign(EditorTabViewModel tab, ScriptOpenRequest request)
    {
        if (request.Problem is { } problem) return ($", but no connection or database was set: {problem.TrimEnd('.')}", "");

        if (request.Connection is { } name)
        {
            var resolution = _ctx.ProjectOf(tab) is { } project
                ? ConnectionNames.Resolve(project.Manifest.Connections, name, project.Manifest.Name)
                : new ConnectionNames.Resolution(null, "no project is open");
            // Not the database either: it was asked for on that connection, not on whatever the tab has instead.
            if (resolution.Connection is not { } named)
                return ($", but its connection was not set: {resolution.Problem}", "");
            _connections.SetTabConnection(tab, named.Id);
        }

        if (tab.ConnectionId is not { } id || _ctx.FindConnection(id) is not { } connection)
            return ($", but database {request.Database} was not set: the tab has no connection to apply it to", "");

        if (request.Database is { } database) _connections.SetTabDatabase(tab, database);

        // Read back rather than assumed: the picker's path can refuse (it never does for a tab this new, but a
        // status line that claims what did not happen is the bug §1.1 names).
        if ((request.Connection is not null && !string.Equals(connection.Name, request.Connection, StringComparison.OrdinalIgnoreCase))
            || (request.Database is not null && tab.DatabaseName != request.Database))
            return ($", but its connection could not be set", "");

        var shown = tab.DatabaseName ?? connection.Database;
        var note = request.Database is not null
                   && !string.Equals(request.Database, connection.Database, StringComparison.Ordinal)
            ? " The database is checked when the tab first runs."
            : "";
        return ($" on {connection.Name}" + (string.IsNullOrEmpty(shown) ? "" : $" › {shown}"), note);
    }

    /// <summary>True when the tab's file is somewhere other than its own project's scripts folder — the tabs
    /// that "Copy into project scripts" is for.</summary>
    public bool IsOutsideProject(EditorTabViewModel tab)
        => tab.ScriptPath is { } path
            && _ctx.ProjectOf(tab) is { } project
            && !IsInProjectScripts(path, project.ScriptsDirectory);

    /// <summary>
    /// Save the tab's buffer as a new script in its project's scripts folder and point the tab at that copy —
    /// "Save As" into the project. The original file is left exactly as it is on disk, unsaved edits included:
    /// they go to the copy, which is the file the tab edits from now on.
    /// </summary>
    /// <returns>The copy's path, or null when nothing was written.</returns>
    public async Task<string?> CopyIntoProjectAsync(EditorTabViewModel tab)
    {
        if (tab.ScriptPath is not { } source || _ctx.ProjectOf(tab) is not { } project) return null;
        if (!IsOutsideProject(tab))
        {
            _ctx.SetStatus($"{Path.GetFileName(source)} is already one of '{project.Manifest.Name}''s scripts.");
            return null;
        }

        var target = Path.Combine(project.ScriptsDirectory,
            FreeName(Path.GetFileName(source), name => _ctx.ScriptStore.FileExists(Path.Combine(project.ScriptsDirectory, name))));
        try
        {
            await _workspace.SaveScriptAsync(tab, target, tab.Text);
        }
        catch (Exception ex)
        {
            _ctx.SetStatus($"Could not copy {Path.GetFileName(source)} into the project: {ex.Message}");
            return null;
        }

        _ctx.SetStatus($"Copied to scripts/{Path.GetFileName(target)} in '{project.Manifest.Name}'; "
                       + $"{source} is unchanged. This tab now edits the copy.");
        return target;
    }

    /// <summary>
    /// Hand the tab to another project: it leaves this project's strip, that project comes on screen, and the
    /// tab runs against that project's default connection. The file does not move.
    /// <para>
    /// Refused while anything on the tab is bound to the connection it is leaving — a running statement, an
    /// open transaction (§1.10's guard table: switching a tab's connection refuses), or grid edits not yet
    /// saved, which would otherwise be written through whichever connection the tab has by then. Its results
    /// are cleared for the same reason: their paging, FK navigation and edits all go through the tab's
    /// connection, and that is about to be a different server.
    /// </para>
    /// </summary>
    /// <returns>Whether the tab moved.</returns>
    public async Task<bool> MoveToProjectAsync(EditorTabViewModel tab, string projectDirectory)
    {
        if (tab.ScriptPath is null || tab.IsScratch)
        {
            _ctx.SetStatus("Only a tab with a named file can move to another project — rename it first.");
            return false;
        }
        if (SamePath(tab.ProjectDirectory, projectDirectory)) return false;
        if (tab.IsRunning)
        {
            _ctx.SetStatus("A query is still running on this tab — cancel it or let it finish before moving it.");
            return false;
        }
        if (TransactionGuard.ReasonToRefuse(_ctx.Transactions, tab, "move it to another project") is { } blocked)
        {
            _ctx.SetStatus(blocked);
            return false;
        }
        if (tab.PendingEditCount > 0)   // the pane's results and every inline zone's
        {
            _ctx.SetStatus("This tab has unsaved grid edits — save or discard them before moving it.");
            return false;
        }

        // Land a pending autosave while the tab still belongs to the project the write was scheduled for.
        if (_ctx.Autosave is { } autosave) await autosave.FlushAsync(tab);

        // Off the strip first, so the outgoing project parks without it and its session.json forgets it.
        _workspace.Detach(tab);
        try
        {
            return await SettleDetachedAsync(tab, projectDirectory);
        }
        finally
        {
            // The move is over, whichever way it went, and only this method knows it. Adopted — back home or by the
            // target — the tab's transit has ended already. Otherwise it was dropped: the target already shows the
            // file, or something threw. No list will hold it again, so its transit ends here and a sweep releases
            // the server cursors of its results now rather than at some later trigger.
            if (_ctx.EndTransit(tab)) _ctx.Continuations.Sweep();
        }
    }

    /// <summary>The rest of <see cref="MoveToProjectAsync"/>, once the tab is off its strip: bring the target on
    /// screen, then adopt the tab there, or back where it was, or drop it for the target's own tab on the file.</summary>
    private async Task<bool> SettleDetachedAsync(EditorTabViewModel tab, string projectDirectory)
    {
        try
        {
            await _openProject(projectDirectory);
        }
        catch (Exception ex)
        {
            // Nowhere to go: put it back where it was rather than lose it.
            _workspace.Adopt(tab);
            _ctx.SetStatus($"Could not open that project: {ex.Message}");
            return false;
        }

        if (_ctx.Project is not { } target || !SamePath(target.Directory, projectDirectory))
        {
            _workspace.Adopt(tab);
            return false;
        }

        // The target already shows this file: keep its tab, not a second one that would save over it — but
        // carry over what was typed here, which the target's tab (same file, same disk baseline) never saw.
        if (_workspace.Tabs.FirstOrDefault(t => SamePath(t.ScriptPath, tab.ScriptPath)) is { } existing)
        {
            if (tab.IsModified && !string.Equals(existing.Text, tab.Text, StringComparison.Ordinal))
            {
                existing.Text = tab.Text;
                _ctx.CommitOpenEdits?.Invoke();   // an edit still in a cell editor must be pending, so its zone is kept
                existing.ClearInlineZones();   // its inline results hung under text that was just replaced
            }
            _workspace.SelectedTab = existing;
            _ctx.SetStatus($"{Path.GetFileName(tab.ScriptPath)} was already open in '{target.Manifest.Name}'.");
            return true;
        }

        tab.ProjectDirectory = target.Directory;
        tab.ConnectionId = _ctx.DefaultConnectionId;
        tab.DatabaseName = null;
        tab.SetFreshResults(Array.Empty<ResultSetViewModel>());
        // Its inline results too: they came from the old project's connection, and saving, paging or counting
        // in them would now run against the new one. Nothing is pending (refused above), so none is kept.
        tab.ClearInlineZones();
        _connections.ApplyConnectionDisplay(tab);
        _workspace.Adopt(tab);
        _scripts.RefreshScripts();

        _ctx.SetStatus($"Moved {Path.GetFileName(tab.ScriptPath)} to '{target.Manifest.Name}'"
                       + (_ctx.DefaultConnectionId is { } id && _ctx.FindConnection(id) is { } c
                           ? $" — it runs against {c.Name} now."
                           : " — pick a connection to run it."));
        return true;
    }

    /// <summary>Pure: <paramref name="fileName"/>, or <c>name (2).sql</c>, <c>name (3).sql</c>… — the first
    /// that <paramref name="taken"/> says is free. A copy never overwrites a script already in the project.</summary>
    public static string FreeName(string fileName, Func<string, bool> taken)
    {
        if (!taken(fileName)) return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){extension}";
            if (!taken(candidate)) return candidate;
        }
    }

    /// <summary>Pure: whether <paramref name="path"/> sits in <paramref name="scriptsDirectory"/>, at any
    /// depth. Scratch counts — it is a subfolder of scripts.</summary>
    public static bool IsInProjectScripts(string path, string scriptsDirectory)
        => ScratchNaming.IsUnderScratch(path, scriptsDirectory);

    private static bool SamePath(string? a, string? b)
    {
        if (a is null || b is null) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.Ordinal); }
        catch { return string.Equals(a, b, StringComparison.Ordinal); }
    }
}
