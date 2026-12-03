using System;
using System.Collections.Generic;
using System.Linq;
using Bearing.Core.Data;

namespace Bearing.App.Connections;

/// <summary>
/// The one rule for a connection name that must not collide with names already in a project — shared by
/// duplicate, paste, import and move-to-project, so every route that lands a connection beside others
/// suffixes it the same way.
/// </summary>
public static class ConnectionNames
{
    /// <summary>
    /// A name none of <paramref name="existing"/> uses (compared case-insensitively). A duplicate always gets
    /// a suffix (two rows reading <c>prod</c> would be worse than useless); a paste, import or move keeps its
    /// name when nothing clashes, because landing in a project that has never seen it should not rename it.
    /// </summary>
    public static string Unique(IEnumerable<string> existing, string baseName, bool alwaysSuffix = true)
    {
        var taken = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!alwaysSuffix && !taken.Contains(baseName)) return baseName;

        var candidate = $"{baseName} (copy)";
        for (var n = 2; taken.Contains(candidate); n++) candidate = $"{baseName} (copy {n})";
        return candidate;
    }

    /// <summary>The match for a name given from outside the window, or why there is none. Exactly one of the
    /// two is set.</summary>
    public sealed record Resolution(ConnectionInfo? Connection, string? Problem);

    /// <summary>
    /// Pure: the connection a name given from outside the window means — <c>bearing file.sql --connection
    /// prod</c>.
    /// <para>
    /// The <c>bearing</c> command's own rule (<c>BearingHost.ResolveAsync</c>): case-insensitive, and two
    /// connections answering to one name is an ambiguity said out loud, never one picked — picking would be
    /// picking a server. Unlike the command it is not limited to exposed connections: this only assigns a tab
    /// in the user's own window and reads nothing (§1.11 is about what another program may read).
    /// </para>
    /// </summary>
    public static Resolution Resolve(IEnumerable<ConnectionInfo> connections, string name, string projectName)
    {
        var matches = connections
            .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();

        return matches.Count switch
        {
            1 => new Resolution(matches[0], null),
            0 => new Resolution(null, $"there is no connection called '{name}' in '{projectName}'"),
            _ => new Resolution(null,
                $"'{name}' matches more than one connection in '{projectName}', so it is ambiguous"),
        };
    }
}
