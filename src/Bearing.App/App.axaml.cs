using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Bearing.App.Controls;
using Bearing.App.Services;
using Bearing.App.ViewModels;
using Bearing.App.Views;
using Bearing.App.Workspace;
using Bearing.Core.Logging;
using Bearing.Core.Workspace;
using Bearing.Data;
using Bearing.App.Demo;
using Bearing.Core.Data;
using Bearing.Demo;
using Bearing.Persistence;
using Bearing.Results;
using Bearing.Sessions;
using Bearing.Updates;

namespace Bearing.App;

public partial class App : Application
{
    public override void Initialize()
    {
        // A submenu ("Copy as ▸", "Export ▸", the schema tree's "Import connections ▸") opens on hover
        // only after Avalonia's DefaultMenuInteractionHandler.MenuShowDelay, which ships at 400 ms — long
        // enough that pointing at one reads as the app not responding. Zero opens it on the frame the pointer
        // arrives. Set here rather than in OnFrameworkInitializationCompleted so the headless UI tests get the
        // same menus the app ships (§4.5): that method's body is guarded on a desktop lifetime.
        //
        // It is one value for two behaviours, so this is a trade, not a free win: the same delay times the
        // *close* of a sibling's submenu, so a pointer sweeping down a menu past "Copy as" now flashes its
        // submenu open and shut instead of ignoring it. Dial it to ~75 ms if that flash costs more than the
        // wait did — it still reads as instant, and it swallows a sweep.
        DefaultMenuInteractionHandler.MenuShowDelay = TimeSpan.Zero;
        // ...and the close-on-sibling half of that trade is what made a submenu vanish while the pointer
        // crossed to it diagonally: the safe triangle swallows sibling enter/exit on the way there.
        SubmenuSafeTriangle.Install();
        AvaloniaXamlLoader.Load(this);
        Theming.ColorSchemes.Install(this);
        // Before Avalonia exports the macOS application menu, which happens after this and before the main
        // window exists — see AppMenuBar.PrepareApplicationMenu.
        AppMenuBar.PrepareApplicationMenu(this);
    }

    /// <summary>
    /// Recolor the app-wide <c>ConnectionBrush</c> from the active connection's environment hex.
    /// Mutating the shared brush's color updates every <c>{DynamicResource ConnectionBrush}</c>
    /// consumer at once (tab accent, dots, results accent, status-bar line). Null/invalid → neutral.
    /// </summary>
    public static void SetConnectionAccent(string? environmentHex)
    {
        if (Current?.Resources.TryGetResource("ConnectionBrush", Current.ActualThemeVariant, out var res) == true
            && res is Avalonia.Media.SolidColorBrush brush)
        {
            brush.Color = Theming.ConnectionColors.Resolve(environmentHex);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            LogStartup("framework init done");

            // Resilience: catch UI-thread exceptions (including those escaping async void handlers),
            // log + show them, and keep the app alive. AppDomain/TaskScheduler backstops live in
            // Program.Main. Surface presents the error dialog on the UI thread, owned by the main window.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                CrashReporter.Report("UI thread", e.Exception);
                e.Handled = true;
            };
            CrashReporter.Surface = (context, ex) =>
                Dispatcher.UIThread.Post(() => Views.ErrorDialog.Show(desktop.MainWindow, context, ex));

            // Demo mode (#64): a whole session served from fixed data, in a temp directory that is deleted on
            // the way out. Decided here, once, because it replaces half the object graph — the provider
            // registry, all four stores and the secret store — and a session cannot be half a demo.
            _demo = DemoMode.Requested(desktop.Args) ? DemoWorkspace.Create() : null;

            var settings = new Settings.SettingsService(new AppSettingsStore());
            // The type scale, before any window is built: the tokens in Tokens.axaml carry defaults, and this
            // overwrites them from settings so the first frame is already at the user's size (#52).
            Theming.FontScale.Apply(settings.Current.UiFontSize, settings.Current.GridFontSize);
            // The palette, for the same reason: a light user should never see a dark first frame.
            Theming.ColorSchemes.Apply(this, settings.Current.ColorScheme);
            // The timezone setting's picker, validation and description live in the app layer: resolving a
            // zone id means TimeZoneInfo, and Core holds abstractions and records only (§2.1, #77).
            Formatting.DisplayTimeZone.InstallSettingsHooks();
            CellFormat.Zone = Formatting.DisplayTimeZone.Resolve(settings.Current.DisplayTimeZone);
            // Grouped digits are a layer *over* CellFormat.Display, not a change to it — the grouped form
            // never leaves the cell's TextBlock (see NumberGrouping).
            Formatting.NumberGrouping.Enabled = settings.Current.GroupNumbersInResults;
            // A typed client-side filter over a large result rebuilds once typing pauses, not per keystroke (#106).
            ResultFilterViewModel.DefaultDebouncer = (delay, work) => DispatcherTimer.RunOnce(work, delay);
            // The demo registry holds the demo provider *instead of* Postgres, not beside it: that is what
            // makes the fake unreachable from any normal connection flow, since in an ordinary session it is
            // not in the graph at all.
            // The demo executor is handed the real statement splitter: it lives in Bearing.Sql, which
            // Bearing.Demo may not reference (§2.2), and without it a multi-statement run — which the demo's
            // own welcome script invites — would return one result set instead of two.
            IProviderRegistry providers = _demo is null
                ? new ProviderRegistry()
                : new DemoProvider(DemoExecutor.Default(
                    sql => Bearing.Sql.StatementSplitter.Split(sql).Select(span => span.Text).ToList()));
            IProjectStore projectStore = _demo?.Projects ?? new JsonProjectStore();
            ISessionStore sessionStore = _demo?.Sessions ?? new JsonSessionStore();
            IQueryLog queryLog = _demo?.QueryLog ?? new SqliteQueryLog(
                retentionDays: settings.Current.QueryLogRetentionDays,
                // The dialect's own lexer decides what a literal is; the store only knows it was handed a
                // string (§2.2). Read once at startup, so a mid-session flip cannot leave half the log
                // redacted and half not.
                redactSql: settings.Current.QueryLogRedactLiterals
                    ? (providerId, sql) => ProviderTraits.For(providerId).Dialect.RedactLiterals(sql)
                    : null);
            IRecentProjects recentProjects = _demo?.RecentProjects ?? new FileRecentProjects();
            // Which saved passwords have logged in on this machine (ids and dates, never a secret). A demo session
            // keeps its own inside its temp directory, like every other store it has (§9.7).
            var verifiedLogins = _demo?.VerifiedLogins ?? new FileVerifiedLogins();
            // When an automatic `aws sso login` last failed, per AWS profile (names and times, never a secret) —
            // the file the `bearing` command honours too, so neither host opens a browser tab the other was just
            // refused. A demo session keeps its own inside its temp directory (§9.7).
            IAwsLoginCooldown awsLoginCooldown = _demo?.AwsLoginCooldown ?? new FileAwsLoginCooldown();

            var vm = new ShellViewModel(providers, projectStore, sessionStore, queryLog, recentProjects,
                dialogs: new Views.DialogService(),
                credentialPrompt: new Views.DialogCredentialPrompt(),
                settings: settings,
                // Browse Azure lists the user's real Azure servers; a demo session touches nothing real (§9.7).
                azureCatalog: _demo is null ? new AzureCatalog() : null,
                verifiedLogins: verifiedLogins);
            // A settings file that can't be written is a status-bar problem, not a crash (§5.2).
            settings.SaveFailed = message => vm.StatusText = message;
            // So is the verified-logins record: it is written from the connect path, off the UI thread.
            verifiedLogins.WriteFailed = message => Dispatcher.UIThread.Post(() => vm.StatusText = message);
            // AWS Session Manager tunnels: where failed-login stamps are kept, and where "AWS login needed … continue
            // in the browser tab" is said. The notice comes from the connecting thread, so it is posted like the
            // line above. LoginOutput stays unset: `aws sso login`'s own lines are for the command's stderr.
            vm.Context.Credentials.Aws.Cooldown = awsLoginCooldown;
            vm.Context.Credentials.Aws.Notice = message => Dispatcher.UIThread.Post(() => vm.StatusText = message);
            LogStartup("vm created");
            var window = new MainWindow { DataContext = vm };

            // The type scale follows the settings live (#52). XAML reads the tokens through
            // {DynamicResource} and updates itself; the results grid is built in code and reads its sizes
            // once, so it is told to re-render — a font setting that waited for the next query would look
            // broken while the user was still moving the dial.
            // A palette switch — from settings, the toggle command, or the OS under "Match system". The token
            // brushes have already been repainted in place; what is left is everything that holds a colour of
            // its own: the editors' TextMate theme, and the results grid, which bakes translucent copies of
            // tokens (row tints, badges) into the cells it builds.
            // One posted re-render however many routes ask for it in the same turn: a scheme picked in
            // Settings repaints (Repainted) *and* raises Changed, and each used to post its own rebuild.
            var resultsRefreshPosted = false;
            void PostResultsRefresh()
            {
                if (resultsRefreshPosted)
                {
                    return;
                }
                resultsRefreshPosted = true;
                Dispatcher.UIThread.Post(() =>
                {
                    resultsRefreshPosted = false;
                    window.RefreshTypeScale();
                });
            }
            Theming.ColorSchemes.Repainted += app =>
            {
                Editing.EditorChrome.ApplyColorScheme(Theming.ColorSchemes.IsLight(app));
                PostResultsRefresh();
            };
            settings.Changed += s =>
            {
                Theming.ColorSchemes.Apply(this, s.ColorScheme);
                Theming.FontScale.Apply(s.UiFontSize, s.GridFontSize);
                // The zone reaches the grid the same way a font size does — the cell text is built in code,
                // so the results have to be re-rendered rather than left to a binding (#77).
                CellFormat.Zone = Formatting.DisplayTimeZone.Resolve(s.DisplayTimeZone);
                Formatting.NumberGrouping.Enabled = s.GroupNumbersInResults;
                PostResultsRefresh();
            };
            LogStartup("window constructed");

            // Self-update (#20). The coordinator owns the policy (one check per launch, honour the setting,
            // never install on its own); the strip above the status bar is its only surface. Restart is a
            // plain window close so the shutdown pipeline below still runs before the updater swaps the
            // install — an update must never be the reason an unsaved buffer or a live query is lost.
            // Messages cross from the coordinator's background work to the UI thread here, as with
            // SettingsService.SaveFailed above.
            var updates = new UpdateCoordinator(
                new VelopackUpdateService(),
                autoUpdateEnabled: () => settings.Current.AutoUpdate,
                requestShutdown: () => Dispatcher.UIThread.Post(() => window.Close()),
                report: message => Dispatcher.UIThread.Post(() => vm.StatusText = message));
            // Release notes. One source — the GitHub Releases API — feeds all three surfaces: the strip's
            // "what's new?", Help ▸ What's New, and the once-per-upgrade greeting below. Velopack carries
            // notes of its own, but only ever for the version it is offering (see GitHubReleaseNotes), so
            // making it a second source would mean two places to look and two ways to be out of date.
            var releaseNotes = new ReleaseNotesCoordinator(
                new GitHubReleaseNotes(),
                runningVersion: AppVersion.Display,
                lastSeenVersion: () => settings.Current.LastSeenVersion,
                // Posted, not called inline: this runs on the thread pool (see the Opened hook below), and
                // SettingsService.Changed drives UI-bound properties on the shell — IsMenuVisible reaches
                // Menu.IsVisible in XAML — so a direct call would trip Avalonia's VerifyAccess on precisely
                // the launches this feature exists for. It also keeps every settings write on one thread,
                // so a background save can't race the window-size write on the shared .tmp path.
                recordSeen: version => Dispatcher.UIThread.Post(
                    () => settings.Update(s => s with { LastSeenVersion = version })),
                // A settings file that already exists means this user has run Bearing before, even though
                // LastSeenVersion is null — see ShowWhatsNewIfUpdatedAsync.
                isFreshInstall: !File.Exists(settings.Location))
            {
                Show = (notes, focus) => Dispatcher.UIThread.Post(
                    () => Views.ReleaseNotesDialog.Open(window, notes, focus)),
                Report = message => Dispatcher.UIThread.Post(() => vm.StatusText = message),
            };
            vm.Updates = new UpdateViewModel(updates, releaseNotes);
            window.Opened += (_, _) => CrashReporter.Observe(
                Task.Run(() => updates.StartAsync()), "update check");
            // The first launch after an update shows that version's notes, once. Off the UI thread and
            // silent on failure, for the same reason the update check above is: nobody opened the app to be
            // told GitHub was unreachable.
            window.Opened += (_, _) => CrashReporter.Observe(
                Task.Run(() => releaseNotes.ShowWhatsNewIfUpdatedAsync()), "release notes");
            // Hand a staged update over on the way out, not when the user clicks Restart: Closed fires only
            // for a close that actually happened, and MainWindow.OnClosing cancels it while a query is
            // running. Staging any earlier would leave the updater waiting on a process that carries on
            // running. Still early enough — the process is alive, which is what the updater waits for.
            window.Closed += (_, _) =>
            {
                if (updates.ApplyIfPending() is { } failure) CrashLog.Note("update apply-on-exit", failure);
                CleanUpDemo();
            };
            // Every exit path, exactly once, mirroring SaveSession above: a killed process (Ctrl+C in the
            // terminal, IDE stop) never fires Closed, and %TEMP% is not reliably swept on Windows — so
            // without this a demo stopped from the debugger leaves its directory for good.
            desktop.ShutdownRequested += (_, _) => CleanUpDemo();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanUpDemo();

            // Window size is persisted state, not a preference — the setting only decides whether it is
            // replayed. Position is deliberately left to the window manager (Wayland won't honour it
            // anyway), and a maximized window isn't recorded, so un-maximizing returns to a real size.
            if (settings.Current is { RestoreWindowSize: true, WindowWidth: { } w, WindowHeight: { } h }
                && w > 200 && h > 200)
            {
                window.Width = w;
                window.Height = h;
            }
            window.Closing += (_, _) =>
            {
                if (window.WindowState != WindowState.Normal) return;
                settings.Update(s => s with { WindowWidth = window.Width, WindowHeight = window.Height });
            };

            // Persist the session on every exit path, exactly once. A window close fires Closing on
            // the UI thread; a killed process (Ctrl+C in the terminal, IDE stop) shuts the runtime
            // down and runs ProcessExit instead. Save is synchronous (no deadlock) and best-effort;
            // the live editor's text is already mirrored into the tab, so the off-UI-thread
            // ProcessExit path skips FlushActiveEditor (which would touch controls off-thread).
            var saved = 0;
            void SaveSession(bool fromUiThread)
            {
                if (Interlocked.Exchange(ref saved, 1) != 0) return;
                if (fromUiThread) window.FlushActiveEditor();
                vm.SaveWorkspace();
                _ = vm.DisposeSessionsAsync();
            }

            window.Closing += (_, _) => SaveSession(fromUiThread: true);
            desktop.ShutdownRequested += (_, _) => SaveSession(fromUiThread: true);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveSession(fromUiThread: false);

            desktop.MainWindow = window;

            // Optional startup timing (set BEARING_STARTUP_TIMING=1) — measures process start → first
            // window shown, and → project/demo restore complete (the off-thread work).
            if (Environment.GetEnvironmentVariable("BEARING_STARTUP_TIMING") is { Length: > 0 })
                window.Opened += (_, _) => LogStartup("window shown");

            // Scripts named on the command line (`bearing file.sql` with no window open). Not in a demo: a demo
            // opens its own throwaway project, and a real file has no business in it (§9.7).
            var scripts = _demo is null ? StartupScripts.Request(desktop.Args) : new ScriptOpenRequest([]);
            // The listener goes with the window: a request arriving during shutdown has nowhere to land.
            window.Closed += (_, _) => StopScriptChannel();

            // Resolve the keychain and restore the project OFF the UI thread — never block startup.
            // Observed so a failure to restore is logged + surfaced rather than lost.
            CrashReporter.Observe(InitializeAsync(vm, settings, window, scripts), "startup initialize");
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task InitializeAsync(
        ShellViewModel vm, Settings.SettingsService settings, Window window, ScriptOpenRequest scripts)
    {
        // One-time cleanup of the removed on-disk secret fallback. Off the UI thread with the rest of startup;
        // it is best-effort and never blocks the app (§5.2).
        LegacySecretFiles.Purge();

        if (_demo is { } demo)
        {
            // The demo's own store, and *before* anything probes the real one: SecretStoreFactory.CreateAsync
            // reaches for the OS keychain, which on Linux can prompt to unlock the keyring — for a session
            // that has no secret to keep. Attaching it here rather than after the probe is what makes the
            // "no keychain call" claim true instead of aspirational (§1.1).
            vm.AttachSecretStore(demo.Secrets, reprobe: _ => Task.FromResult(demo.Secrets));
            // A demo opens its own throwaway project rather than the last-used one: the user's real project
            // is neither read nor written, and there is nothing in the recent list to go back to because
            // this one is never added to it (#64).
            await vm.StartDemoAsync(demo.ProjectDirectory, DemoMode.WelcomeScript);
            LogStartup("demo ready");
            return;
        }

        var secretStore = await SecretStoreFactory.CreateAsync();
        // The same call is handed over as the re-probe: this one runs very early, and a keyring that wasn't
        // serving yet at this instant would otherwise pin the whole session into storing nothing.
        vm.AttachSecretStore(secretStore, reprobe: SecretStoreFactory.CreateAsync);

        // Reopen the last-used project; fall back to the default project on first run (or if it's gone).
        await vm.ResumeLastProjectAsync(DefaultProjectDirectory());
        // Opt-in convenience: seed the local pagila demo connection only when BEARING_SEED_DEMO is set.
        // By default a fresh profile starts as an empty project — no connections, no history.
        if (Environment.GetEnvironmentVariable("BEARING_SEED_DEMO") is { Length: > 0 })
            // 55434 to match build/test-db.sh, which is the pagila this points at. It used to say 5434,
            // where a developer machine can have something else entirely listening (§4.2).
            await vm.Connections.SeedDemoConnectionAsync("localhost", 55434, "pagila", "postgres", "squirrel");
        LogStartup("project ready");

        // After the project, so they land in it: the last one used, which is what a cold `bearing file.sql`
        // promises.
        if (scripts.Paths.Count > 0) await vm.OpenScriptFilesAsync(scripts);

        // Only now, for the same reason — a request that arrived before a project was open would have no
        // project to open into. A later `bearing file.sql` comes here instead of starting a second window,
        // whose session.json would race this one's (see ScriptOpenChannel).
        _scriptChannel = ScriptOpenChannel.Listen(request => Dispatcher.UIThread.Post(() =>
            CrashReporter.Observe(OpenFromCommandAsync(vm, window, request), "open script from command")));
    }

    /// <summary>The window's half of <c>bearing file.sql</c>: open the files, then come forward — the person
    /// who typed the command is looking at a terminal, not at us.</summary>
    private static async Task OpenFromCommandAsync(ShellViewModel vm, Window window, ScriptOpenRequest request)
    {
        await vm.OpenScriptFilesAsync(request);
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Listening for <c>bearing file.sql</c>; null in a demo, in tests, and when the pipe could not
    /// be created.</summary>
    private static ScriptOpenChannel.Listener? _scriptChannel;

    private static void StopScriptChannel()
    {
        if (Interlocked.Exchange(ref _scriptChannel, null) is { } channel)
            CrashReporter.Observe(channel.DisposeAsync().AsTask(), "script channel stop");
    }

    /// <summary>The demo session's throwaway workspace, or null in an ordinary session (#64).</summary>
    private static Demo.DemoWorkspace? _demo;

    private static int _demoCleaned;

    /// <summary>
    /// Delete the demo's temp directory, once, from whichever exit path gets there first.
    /// <para>
    /// The wait happens on a pool thread, not the caller's: this runs from the UI thread on a window close,
    /// and blocking that thread on work whose continuations want it is a deadlock — the wait would time out
    /// and leave the directory behind. Capped so a stuck delete cannot hold the exit, and swallowed at the
    /// end because a demo that cannot tidy up must not become a crash on the way out (§5.2).
    /// </para>
    /// </summary>
    private static void CleanUpDemo()
    {
        if (_demo is not { } demo) return;
        if (Interlocked.Exchange(ref _demoCleaned, 1) != 0) return;

        try
        {
            if (!Task.Run(() => demo.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(2)))
                CrashLog.Note("demo cleanup", "timed out; the temp directory was left for the OS to collect");
        }
        catch (Exception ex) { CrashLog.Note("demo cleanup", ex.Message); }
    }

    /// <summary>Write a startup milestone (ms since process start) when BEARING_STARTUP_TIMING is set.</summary>
    internal static void LogStartup(string milestone)
    {
        if (Environment.GetEnvironmentVariable("BEARING_STARTUP_TIMING") is not { Length: > 0 }) return;
        try
        {
            var since = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
            Console.Error.WriteLine($"[startup] {milestone}: {since.TotalMilliseconds:F0} ms");
        }
        catch { /* best-effort diagnostic */ }
    }

    private static string DefaultProjectDirectory()
        => Path.Combine(BearingPaths.DataDir, "projects", "default");
}
