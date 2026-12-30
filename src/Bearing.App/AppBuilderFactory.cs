using System;
using System.Collections.Generic;
using Avalonia;

namespace Bearing.App;

/// <summary>
/// Shared Avalonia configuration, used by the desktop entry point and the headless UI tests (#62).
/// <para>
/// The two differ in exactly one call — the desktop app detects a real windowing platform, the tests
/// substitute the headless one — so that call is the only thing left to the caller. Everything else must be
/// identical: <see cref="App"/> itself (and with it the token dictionaries every code-built visual resolves
/// through) and the Inter font the whole UI measures against. A test app that configured its own subset would
/// be asserting against a different app than the one that ships.
/// </para>
/// </summary>
public static class AppBuilderFactory
{
    /// <summary>Everything both entry points share; the caller adds the windowing platform.</summary>
    public static AppBuilder Configure() =>
        AppBuilder.Configure<App>()
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// The window's X11 class (<c>WM_CLASS</c>), which is how a Linux desktop ties a running window to the
    /// launcher that started it. It has to equal the launcher's <c>StartupWMClass</c>, or GNOME shows the
    /// pinned icon <i>and</i> a second, generic one for the window.
    /// <para>
    /// Stated rather than left to Avalonia, whose default is the entry assembly's name — which silently
    /// became <c>bearing-app</c> when the window's executable was renamed for the CLI (§1.11). It is the
    /// Velopack pack id because <c>vpk</c> writes exactly that into the AppImage's own desktop entry, which
    /// is what an AppImage integrator installs; <c>build/release.sh</c>'s launcher uses the same value.
    /// </para>
    /// </summary>
    public const string WindowClass = "BearingSql";

    /// <summary>The desktop entry point's builder: the shared configuration on the real platform.</summary>
    /// <para>The macOS native menu bar is switched on here, not in <see cref="Configure"/>: the headless tests
    /// build the same window and keep the in-window bar they assert against.</para>
    public static AppBuilder BuildAvaloniaApp()
    {
        Views.AppMenuBar.Enabled = OperatingSystem.IsMacOS();
        return Configure()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = WindowClass })
            .With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = MacRenderingModes(Environment.GetEnvironmentVariable(MacRendererVariable)),
            });
    }

    /// <summary>Environment variable that picks the macOS renderer for one launch: <c>metal</c>,
    /// <c>opengl</c> or <c>software</c>. Anything else, or nothing, is the default below.</summary>
    public const string MacRendererVariable = "BEARING_MAC_RENDERER";

    /// <summary>
    /// The macOS rendering modes to try, in order: OpenGL, then software — <b>not Metal</b>, which Avalonia 12
    /// made its first choice (its documentation still names OpenGL).
    /// <para>
    /// Avalonia #22297 (open as of 12.1): under Metal a new native popup window's first frame is rendered
    /// synchronously on the UI thread, and the UI can freeze while it waits. A recording of Bearing on an
    /// M1 MacBook shows what that report describes — with the completion popup open the editor stopped for
    /// about a second at a time and then replayed the keys typed meanwhile. The report says the freeze does
    /// not reproduce with Metal off or with popups embedded in the window; this takes the first, which
    /// leaves every popup a real window and is the renderer Avalonia 11 used.
    /// </para>
    /// <para>
    /// <b>Not measured on a Mac by whoever wrote this</b> — the cause is the upstream report's, matched to
    /// the recording by its symptom. The variable is there so it can be settled on one machine:
    /// <c>BEARING_MAC_RENDERER=metal</c> puts Metal first again. Revisit when #22297 is fixed.
    /// </para>
    /// </summary>
    public static IReadOnlyList<AvaloniaNativeRenderingMode> MacRenderingModes(string? requested)
        => requested?.Trim().ToLowerInvariant() switch
        {
            "metal" => [AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software],
            "software" => [AvaloniaNativeRenderingMode.Software],
            _ => [AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software],
        };
}
