using System.Globalization;
using System.Text.Json;
using Bearing.Core.Data;
using Bearing.Core.Workspace;

namespace Bearing.Persistence;

/// <summary>
/// <see cref="IVerifiedLogins"/> kept in <c>verified-logins.json</c> in the app's data directory: a JSON object
/// of connection id → the UTC date (<c>yyyy-MM-dd</c>) its saved password first logged in. Ids and dates only —
/// nothing here is a secret, and nothing here may become one (§1.1).
/// <para>
/// Best-effort (§5.2). A missing, unreadable or malformed file reads as "nothing verified" — the behaviour before
/// this record existed, which is to ask. A write that fails keeps the in-memory state for the session and says
/// so through <see cref="WriteFailed"/>; it never throws.
/// </para>
/// </summary>
public sealed class FileVerifiedLogins : IVerifiedLogins
{
    private const string DateFormat = "yyyy-MM-dd";

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private Dictionary<Guid, string>? _entries;

    public FileVerifiedLogins(string? path = null, Func<DateTimeOffset>? now = null)
    {
        _path = path ?? Path.Combine(BearingPaths.DataDir, "verified-logins.json");
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>A write that failed, as a sentence for the status line. Raised on the caller's thread.</summary>
    public Action<string>? WriteFailed { get; set; }

    public bool IsVerified(Guid connectionId)
    {
        lock (_gate) return Entries().ContainsKey(connectionId);
    }

    public void MarkVerified(Guid connectionId)
    {
        string? failure;
        lock (_gate)
        {
            var entries = Entries();
            // The first date stays: a record rewritten on every connect would be a file write per login.
            if (entries.ContainsKey(connectionId)) return;
            entries[connectionId] = _now().UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture);
            failure = Write(entries);
        }
        if (failure is not null) WriteFailed?.Invoke(failure);
    }

    public void Forget(Guid connectionId)
    {
        string? failure;
        lock (_gate)
        {
            var entries = Entries();
            if (!entries.Remove(connectionId)) return;
            failure = Write(entries);
        }
        if (failure is not null) WriteFailed?.Invoke(failure);
    }

    /// <summary>Under <see cref="_gate"/>: the entries, read from disk on first use.</summary>
    private Dictionary<Guid, string> Entries() => _entries ??= Read();

    private Dictionary<Guid, string> Read()
    {
        var entries = new Dictionary<Guid, string>();
        try
        {
            if (!File.Exists(_path)) return entries;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return entries;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                // An entry that is not an id with a date is skipped, not trusted: a hand-edit must not make a
                // connection read as verified on the strength of a value this class never wrote.
                if (Guid.TryParse(property.Name, out var id)
                    && property.Value.ValueKind == JsonValueKind.String
                    && DateTime.TryParseExact(property.Value.GetString(), DateFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _))
                    entries[id] = property.Value.GetString()!;
            }
        }
        catch (Exception)
        {
            // Unreadable or malformed: nothing verified, which asks — the safe direction (§5.2).
            entries.Clear();
        }
        return entries;
    }

    /// <summary>Under <see cref="_gate"/>: write the entries; the failure sentence, or null when written.</summary>
    private string? Write(Dictionary<Guid, string> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var json = JsonSerializer.Serialize(
                entries.ToDictionary(e => e.Key.ToString("D"), e => e.Value),
                new JsonSerializerOptions { WriteIndented = true });
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
            LocalFilePermissions.Harden(_path);
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not save the record of verified logins: {SafeErrorText.Of(ex)}";
        }
    }
}
