using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bearing.Core.Data;

namespace Bearing.App.Connections;

/// <summary>
/// Copying connections to and from the clipboard as text (#56). Plain JSON rather than a private in-process
/// format on purpose: the useful version of "copy a connection" is pasting it into a chat message or a
/// ticket for a colleague, which an in-process format cannot do, and a colleague pasting it back has to get
/// the same connection out.
///
/// <para><b>No passwords, ever.</b> The clipboard is world-readable to every process on the machine and
/// survives in clipboard managers, which is the opposite of the posture in §1.1 — a password reaches the OS
/// keychain and nowhere else. The identity goes too: an <see cref="ConnectionInfo.Id"/> is the secret-store
/// lookup key, so pasting one back would point a second connection at the first one's password. Paste mints
/// a fresh Guid.</para>
///
/// <para>Pure and self-contained, so the round trip is testable without a clipboard, a window, or a live
/// server (§2.5, §4.3).</para>
/// </summary>
public static class ConnectionClipboard
{
    /// <summary>Marks the payload as ours, so <see cref="TryRead"/> can decline arbitrary JSON that happens
    /// to have the right field names rather than pasting a half-populated connection.</summary>
    public const string Kind = "bearing.connections";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>One connection's shareable shape. Deliberately not <see cref="ConnectionInfo"/>: that record
    /// carries the id, and a payload that can't express one can't leak one.</summary>
    public sealed record Entry
    {
        public string Name { get; init; } = "";
        public string ProviderId { get; init; } = "postgres";
        public string Host { get; init; } = "localhost";
        public int Port { get; init; } = 5432;
        public string Database { get; init; } = "";
        public string User { get; init; } = "";
        public string? Folder { get; init; }
        public string? Environment { get; init; }
        public string? EnvironmentColor { get; init; }
        public bool RequireWriteConfirmation { get; init; }
        // The security settings, which this record used to omit — so copying a Verify Full connection pasted
        // one on the driver default, and copying a read-only one would have pasted a writable one. A payload
        // that cannot express a setting silently downgrades it, which for these three is the whole point of
        // having them (#23 / #99 / #105).
        public TlsMode Tls { get; init; } = TlsPolicy.Default;
        public bool ReadOnly { get; init; }
        public int StatementTimeoutSeconds { get; init; } = SessionPolicy.NoTimeout;
        // Manual commit joins them for the same reason, though it is a safety setting of a different kind —
        // client-side rather than asked of the server (#131). Pasting a manual-commit connection as an
        // auto-commit one is the same silent downgrade.
        public bool ManualCommit { get; init; }
        // The scan confirmation is a client-side safety setting of the same kind: a paste that dropped an
        // explicit "off" would silently ask again, and one that dropped nothing is the default (true).
        public bool ConfirmFullScans { get; init; } = true;
        // Not a safety setting, but it decides what the SQL computes (#163), so a paste that dropped an
        // explicit UTC would silently move the recipient's `::date` results to their own zone. Copied as the
        // setting, not the resolved zone: "local" means whoever's machine the connection lands on.
        public string? SessionTimeZone { get; init; }
        // ExternalAccess is deliberately NOT here, and it is the one omission in this record that is a
        // decision rather than an oversight — the reflection test names it for exactly that reason.
        //
        // Every setting above preserves a *restriction* when it is carried, so dropping one downgrades the
        // pasted connection and the comment above says why that must not happen. Exposure runs the other
        // way: carrying it would grant a third party access on whatever machine the paste lands on, and the
        // person pasting never made that decision. The asymmetry in what it costs to be wrong settles it —
        // a lost restriction announces itself the first time a write is refused, while an arrived-with
        // permission is invisible until something uses it.
        //
        // This is not in tension with the field travelling in project.json (see ConnectionInfo.ExternalAccess).
        // Opening a shared project is taking that project's configuration as a whole, exposure visible in the
        // connection list with it; a paste mints a fresh id and a fresh connection in the recipient's own
        // project, which is them authoring one rather than accepting one. Re-exposing it is one checkbox.
        public CredentialKind CredentialKind { get; init; } = CredentialKind.StoredPassword;
        // Carried: without it the paste arrives with an empty User and no way to fill it, and fails to log in.
        public bool UserFromEntraLogin { get; init; }
        public Dictionary<string, string> Options { get; init; } = new();
        // The route and its pinned host key (a pin is a restriction — dropping it would let the paste trust
        // whatever key it meets first). Never a secret: the SSH password lives under the source's id.
        public SshTunnel? SshTunnel { get; init; }
        // The other route, carried for the reason the SSH one is: a paste that dropped it would arrive as a
        // direct connection to a host only the bastion can reach. A profile name, a region and two tag values —
        // nothing in it is a secret, and no secret is kept anywhere for it (the aws process resolves the profile).
        public AwsTunnel? AwsTunnel { get; init; }
    }

    private sealed record Payload(string Kind, int Version, List<Entry> Connections);

    /// <summary>Render connections as clipboard text.</summary>
    public static string Write(IEnumerable<ConnectionInfo> connections)
        => JsonSerializer.Serialize(
            new Payload(Kind, 1, connections.Select(ToEntry).ToList()), Options);

    /// <summary>
    /// Parse clipboard text back into connections, each with a <b>fresh</b> id and no password. Returns
    /// false for anything that isn't one of our payloads — malformed JSON, another app's JSON, or a plain
    /// string — so a paste gesture over unrelated clipboard content does nothing rather than something
    /// surprising.
    /// </summary>
    public static bool TryRead(string? text, out IReadOnlyList<ConnectionInfo> connections)
    {
        connections = Array.Empty<ConnectionInfo>();
        if (string.IsNullOrWhiteSpace(text)) return false;

        Payload? payload;
        try { payload = JsonSerializer.Deserialize<Payload>(text, Options); }
        catch (JsonException) { return false; }

        if (payload is null
            || !string.Equals(payload.Kind, Kind, StringComparison.Ordinal)
            || payload.Connections is not { Count: > 0 })
            return false;

        connections = payload.Connections.Select(FromEntry).ToList();
        return true;
    }

    private static Entry ToEntry(ConnectionInfo c) => new()
    {
        Name = c.Name,
        ProviderId = c.ProviderId,
        Host = c.Host,
        Port = c.Port,
        Database = c.Database,
        User = c.User,
        Folder = c.Folder,
        Environment = c.Environment,
        EnvironmentColor = c.EnvironmentColor,
        RequireWriteConfirmation = c.RequireWriteConfirmation,
        // Resolve rather than copy the field: a connection still carrying its mode in the legacy options bag
        // must paste as the mode it actually runs on, not as the untouched default (#23).
        Tls = TlsPolicy.Resolve(c),
        ReadOnly = c.ReadOnly,
        ManualCommit = c.ManualCommit,
        ConfirmFullScans = c.ConfirmFullScans,
        StatementTimeoutSeconds = c.StatementTimeoutSeconds,
        SessionTimeZone = c.SessionTimeZone,
        CredentialKind = c.CredentialKind,
        UserFromEntraLogin = c.UserFromEntraLogin,
        Options = c.Options.ToDictionary(kv => kv.Key, kv => kv.Value),
        SshTunnel = c.SshTunnel,
        AwsTunnel = c.AwsTunnel,
    };

    private static ConnectionInfo FromEntry(Entry e) => new()
    {
        Id = Guid.NewGuid(),   // never the source's — that id is its secret-store key
        Name = string.IsNullOrWhiteSpace(e.Name) ? "Connection" : e.Name,
        ProviderId = string.IsNullOrWhiteSpace(e.ProviderId) ? "postgres" : e.ProviderId,
        Host = e.Host,
        Port = e.Port,
        Database = e.Database,
        User = e.User,
        Folder = FolderPath.Normalize(e.Folder),
        Environment = e.Environment,
        EnvironmentColor = e.EnvironmentColor,
        RequireWriteConfirmation = e.RequireWriteConfirmation,
        Tls = e.Tls,
        ReadOnly = e.ReadOnly,
        ManualCommit = e.ManualCommit,
        ConfirmFullScans = e.ConfirmFullScans,
        StatementTimeoutSeconds = e.StatementTimeoutSeconds,
        SessionTimeZone = e.SessionTimeZone,
        CredentialKind = e.CredentialKind,
        UserFromEntraLogin = e.UserFromEntraLogin,
        Options = e.Options,
        SshTunnel = e.SshTunnel,
        AwsTunnel = e.AwsTunnel,
    };
}
