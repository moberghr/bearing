namespace Bearing.Persistence;

/// <summary>
/// What <c>bearing file.sql [--connection name [--database db]]</c> asks a Bearing window to do: open these
/// scripts and, when a connection is named, put each new tab on it.
/// <para>
/// Here rather than in either host because three processes speak it — the command sends it, a fresh
/// <c>bearing-app</c> reads it from its arguments, and an open window reads it off <see cref="ScriptOpenChannel"/> —
/// and the command may not reference the app (§2.2). <see cref="ToArguments"/> and <see cref="FromArguments"/>
/// are the one launch encoding, so the two sides cannot drift.
/// </para>
/// <para>
/// The connection is a <b>name</b>, resolved by the window in the project the scripts open in; a database on its
/// own applies to whatever connection the tab gets anyway. Either may be given without the other. Nothing here
/// connects or reads anything: the window only assigns the tab, as its picker would.
/// </para>
/// </summary>
public sealed record ScriptOpenRequest(IReadOnlyList<string> Paths, string? Connection = null, string? Database = null)
{
    /// <summary>Whether this asks for more than opening: a connection or a database for the new tabs. Such a
    /// request needs version 2 of <see cref="ScriptOpenChannel"/>, which an older window refuses.</summary>
    public bool NamesTarget => Connection is not null || Database is not null;

    public const string ConnectionOption = "--connection";
    public const string DatabaseOption = "--database";

    /// <summary>Set only by <see cref="FromArguments"/>, when the launch arguments named a connection in a shape
    /// the command never produces (a blank or missing value). The scripts still open, with no connection or
    /// database set, and the window says this.</summary>
    public string? Problem { get; init; }

    /// <summary>The arguments that start <c>bearing-app</c> on this request: the paths, then the options.</summary>
    public IReadOnlyList<string> ToArguments()
    {
        var args = new List<string>(Paths);
        if (Connection is not null) args.AddRange([ConnectionOption, Connection]);
        if (Database is not null) args.AddRange([DatabaseOption, Database]);
        return args;
    }

    /// <summary>
    /// Pure: the request in a launch's arguments. A script is an argument ending in <c>.sql</c> (the command's
    /// rule, <c>CliParser.IsScriptPath</c>), made absolute against <paramref name="workingDirectory"/> (this
    /// process's when null); the value after <c>--connection</c> or <c>--database</c> is never one, whatever
    /// it ends in. Anything else — <c>--demo</c> — is not this method's business.
    /// </summary>
    public static ScriptOpenRequest FromArguments(IReadOnlyList<string>? args, string? workingDirectory = null)
    {
        var paths = new List<string>();
        string? connection = null, database = null, problem = null;
        if (args is null) return new ScriptOpenRequest(paths);

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is ConnectionOption or DatabaseOption)
            {
                // A blank value is a missing one (§1.11e): a shell variable that expanded to nothing.
                var value = i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]) ? args[++i] : null;
                if (value is null) problem ??= $"{arg} was given without a value.";
                else if (arg == ConnectionOption) connection = value;
                else database = value;
                continue;
            }

            if (arg.StartsWith('-') || !arg.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                paths.Add(workingDirectory is null ? Path.GetFullPath(arg) : Path.GetFullPath(arg, workingDirectory));
            }
            catch { /* not a usable path; nothing a launch can say about it */ }
        }

        // A malformed request opens its scripts with no connection at all, rather than half of what it named.
        return problem is null
            ? new ScriptOpenRequest(paths, connection, database)
            : new ScriptOpenRequest(paths) { Problem = problem };
    }

    /// <summary>
    /// Pure: <paramref name="args"/> with each script made absolute and everything else — the option values
    /// included, whatever they end in — exactly as it was. For a launch that hands its arguments to another
    /// process starting somewhere else.
    /// </summary>
    public static string[] WithAbsoluteScripts(IReadOnlyList<string> args, string? workingDirectory = null)
    {
        var result = new string[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            result[i] = args[i];
            if (args[i] is ConnectionOption or DatabaseOption)
            {
                if (i + 1 < args.Count) { i++; result[i] = args[i]; }
                continue;
            }
            if (FromArguments([args[i]], workingDirectory).Paths is [var path]) result[i] = path;
        }
        return result;
    }
}
