using System.Globalization;
using System.Text.Json;
using Bearing.Core.Workspace;

namespace Bearing.Persistence;

/// <summary>
/// <see cref="IAwsLoginCooldown"/> kept in <c>aws-login-cooldown.json</c> in the app's data directory: a JSON
/// object of AWS profile name → the UTC time an automatic <c>aws sso login</c> for it last failed. Profile names
/// and times only — nothing here is a secret, and nothing here may become one (§1.1, §1.9c).
/// <para>
/// <b>Two kinds of process share this file</b> — the app and any number of <c>bearing</c> runs — so, unlike
/// <see cref="FileVerifiedLogins"/>, nothing read from it is kept: every <see cref="FailedAt"/> reads the file
/// again, and a write reads it again and changes only its own profile's entry. A cached map would hide the other
/// host's stamp and could bring back one it cleared. Two writers at the same instant can still lose one of the
/// two changes (the last replace wins); a lost stamp costs one more browser tab, a lost clear at most the rest
/// of a cooldown.
/// </para>
/// <para>
/// Best-effort (§5.2). A missing, unreadable or malformed file reads as "no stamp". A stamp that could not be
/// written is kept in memory, so this process still honours it; a clear that could not be written leaves the
/// file's stamp to run out. Nothing here throws.
/// </para>
/// </summary>
public sealed class FileAwsLoginCooldown : IAwsLoginCooldown
{
    private readonly string _path;
    private readonly object _gate = new();

    /// <summary>Stamps this process could not write — never a copy of the file.</summary>
    private readonly Dictionary<string, DateTimeOffset> _unwritten = new(StringComparer.Ordinal);

    public FileAwsLoginCooldown(string? path = null)
        => _path = path ?? Path.Combine(BearingPaths.DataDir, "aws-login-cooldown.json");

    public DateTimeOffset? FailedAt(string profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return null;
        lock (_gate)
        {
            // The later of the two: a stamp this process could not write must not be hidden by an older one
            // the file still holds.
            var hasWritten = Read().TryGetValue(profile, out var written);
            if (!_unwritten.TryGetValue(profile, out var kept)) return hasWritten ? written : null;
            return hasWritten && written > kept ? written : kept;
        }
    }

    public void MarkFailed(string profile, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(profile)) return;
        lock (_gate)
        {
            var entries = Read();
            entries[profile] = at.ToUniversalTime();
            if (Write(entries)) _unwritten.Remove(profile);
            else _unwritten[profile] = at.ToUniversalTime();
        }
    }

    public void Clear(string profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return;
        lock (_gate)
        {
            _unwritten.Remove(profile);
            var entries = Read();
            if (entries.Remove(profile)) Write(entries);
        }
    }

    /// <summary>The file as it is now. Anything that is not a profile name with a time is skipped: a hand-edit
    /// must not start a cooldown on the strength of a value this class never wrote.</summary>
    private Dictionary<string, DateTimeOffset> Read()
    {
        var entries = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_path)) return entries;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return entries;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(property.Name)
                    && property.Value.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                    entries[property.Name] = at;
            }
        }
        catch (Exception)
        {
            // Unreadable or malformed: no stamp, which lets a login run — what happened before this file
            // existed (§5.2).
            entries.Clear();
        }
        return entries;
    }

    /// <summary>Replace the file with <paramref name="entries"/>; false when it could not be written.</summary>
    private bool Write(Dictionary<string, DateTimeOffset> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var json = JsonSerializer.Serialize(
                entries.ToDictionary(e => e.Key, e => e.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
                new JsonSerializerOptions { WriteIndented = true });
            // Its own temporary name: another process writing at the same moment must not share it.
            var tmp = $"{_path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
            LocalFilePermissions.Harden(_path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
