using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Xunit;

namespace Bearing.Persistence.Tests;

public class WorkspacePersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Project_round_trips_manifest_and_creates_scripts_dir()
    {
        var dir = Path.Combine(_root, "proj");
        var store = new JsonProjectStore();

        var created = await store.CreateAsync(dir, "Analytics", CancellationToken.None);
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            ProviderId = "postgres",
            Host = "db.internal",
            Port = 5432,
            Database = "analytics",
            User = "reader",
            ReadOnly = true,
            StatementTimeoutSeconds = 30,
            SessionTimeZone = "UTC",
            Options = new Dictionary<string, string> { ["sslmode"] = "require", ["search_path"] = "public,reporting" },
        });
        await store.SaveAsync(created, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(dir, "scripts")));

        var manifestText = await File.ReadAllTextAsync(Path.Combine(dir, "project.json"));
        // No password field/secret is ever persisted to the manifest (secrets live only in the secret store).
        // Target the JSON key rather than the bare word so it doesn't false-match the "StoredPassword" enum value.
        Assert.DoesNotContain("\"password\"", manifestText, StringComparison.OrdinalIgnoreCase);

        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.Equal("Analytics", reopened.Manifest.Name);
        var conn = Assert.Single(reopened.Manifest.Connections);
        Assert.Equal("prod", conn.Name);
        Assert.Equal("analytics", conn.Database);
        Assert.Equal("require", conn.Options["sslmode"]);
        // The safety settings travel in the project file, which is the point of them being fields on the
        // record rather than app-local settings: a shared project carries them to whoever opens it
        // (#99 / #105).
        Assert.True(conn.ReadOnly);
        Assert.Equal(30, conn.StatementTimeoutSeconds);
        // As does the session zone (#163): a team that pins a connection to UTC means every member's `::date`.
        Assert.Equal("UTC", conn.SessionTimeZone);
    }

    [Fact]
    public async Task A_project_written_before_the_safety_settings_existed_still_opens()
    {
        // The back-compat mechanism this relies on: a missing property deserializes to the member default,
        // which is how CredentialKind and Tls were added too. A project file from an older build must not
        // come back read-only, and must not come back with a timeout nobody set.
        var dir = Path.Combine(_root, "old");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "project.json"), """
            {
              "schemaVersion": 1,
              "name": "Legacy",
              "connections": [
                { "id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "name": "prod",
                  "providerId": "postgres", "host": "db.internal", "port": 5432,
                  "database": "analytics", "user": "reader" }
              ]
            }
            """);

        var reopened = await new JsonProjectStore().OpenAsync(dir, CancellationToken.None);
        var conn = Assert.Single(reopened.Manifest.Connections);

        Assert.False(conn.ReadOnly);
        Assert.Equal(0, conn.StatementTimeoutSeconds);
        // Null is this machine's zone (#163) — deliberately a change for an old file, see ConnectionInfo.
        Assert.Null(conn.SessionTimeZone);
    }

    [Fact]
    public async Task Connection_environment_round_trips_and_defaults_null_when_absent()
    {
        var dir = Path.Combine(_root, "envproj");
        var store = new JsonProjectStore();
        var created = await store.CreateAsync(dir, "Envs", CancellationToken.None);
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
            Environment = "production",
            EnvironmentColor = "#E5484D",
        });
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "untagged",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
        });
        await store.SaveAsync(created, CancellationToken.None);

        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        var prod = reopened.Manifest.Connections.Single(c => c.Name == "prod");
        Assert.Equal("production", prod.Environment);
        Assert.Equal("#E5484D", prod.EnvironmentColor);

        var untagged = reopened.Manifest.Connections.Single(c => c.Name == "untagged");
        Assert.Null(untagged.Environment);
        Assert.Null(untagged.EnvironmentColor);
    }

    [Fact]
    public async Task CredentialKind_round_trips_and_defaults_to_stored_password_for_legacy_manifests()
    {
        var dir = Path.Combine(_root, "credproj");
        var store = new JsonProjectStore();
        var created = await store.CreateAsync(dir, "Creds", CancellationToken.None);
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "azure",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
            CredentialKind = CredentialKind.EntraToken,
        });
        await store.SaveAsync(created, CancellationToken.None);

        // New kind serializes as a readable string and round-trips.
        var manifestText = await File.ReadAllTextAsync(Path.Combine(dir, "project.json"));
        Assert.Contains("\"EntraToken\"", manifestText);
        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.Equal(CredentialKind.EntraToken, reopened.Manifest.Connections.Single().CredentialKind);

        // A legacy manifest with no credentialKind property deserializes to the stored-password default.
        // credentialKind is a middle field (requireWriteConfirmation/options follow), so its own line
        // carries the trailing comma — dropping the whole line keeps the JSON valid.
        var legacy = string.Join('\n',
            manifestText.Split('\n').Where(l => !l.Contains("credentialKind")));
        Assert.DoesNotContain("credentialKind", legacy);
        await File.WriteAllTextAsync(Path.Combine(dir, "project.json"), legacy);
        var legacyOpened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.Equal(CredentialKind.StoredPassword, legacyOpened.Manifest.Connections.Single().CredentialKind);
    }

    /// <summary>
    /// The project file is where exposure is written down, so this is the setting actually taking effect.
    /// The legacy half is the one that matters: every project.json in existence today has no such property,
    /// and all of them have to open as not exposed.
    /// </summary>
    [Fact]
    public async Task ExternalAccess_round_trips_and_defaults_to_none_for_legacy_manifests()
    {
        var dir = Path.Combine(_root, "extproj");
        var store = new JsonProjectStore();
        var created = await store.CreateAsync(dir, "Exposed", CancellationToken.None);
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "reporting",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
            ExternalAccess = ExternalAccess.ReadOnly,
        });
        await store.SaveAsync(created, CancellationToken.None);

        var manifestText = await File.ReadAllTextAsync(Path.Combine(dir, "project.json"));
        Assert.Contains("\"externalAccess\": \"ReadOnly\"", manifestText);
        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.Equal(ExternalAccess.ReadOnly, reopened.Manifest.Connections.Single().ExternalAccess);

        // A manifest written before the setting existed. externalAccess sits between manualCommit and tls,
        // so its own line carries the trailing comma and dropping it keeps the JSON valid.
        var legacy = string.Join('\n',
            manifestText.Split('\n').Where(l => !l.Contains("externalAccess")));
        Assert.DoesNotContain("externalAccess", legacy);
        await File.WriteAllTextAsync(Path.Combine(dir, "project.json"), legacy);

        var legacyOpened = await store.OpenAsync(dir, CancellationToken.None);
        var conn = legacyOpened.Manifest.Connections.Single();
        Assert.Equal(ExternalAccess.None, conn.ExternalAccess);
        Assert.Null(ExternalAccessPolicy.ForExternalHost(conn));
    }

    /// <summary>
    /// The scan confirmation is a safety setting, so the half that matters is the legacy one: every
    /// project.json written before it existed has no such property and must open with the question still
    /// asked.
    /// </summary>
    [Fact]
    public async Task ConfirmFullScans_round_trips_and_defaults_to_true_for_legacy_manifests()
    {
        var dir = Path.Combine(_root, "scanproj");
        var store = new JsonProjectStore();
        var created = await store.CreateAsync(dir, "Scans", CancellationToken.None);
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "tables",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
            ConfirmFullScans = false,
        });
        await store.SaveAsync(created, CancellationToken.None);

        var manifestText = await File.ReadAllTextAsync(Path.Combine(dir, "project.json"));
        Assert.Contains("\"confirmFullScans\": false", manifestText);
        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.False(reopened.Manifest.Connections.Single().ConfirmFullScans);

        // A manifest written before the setting existed: its own line is dropped, and the options entry
        // that follows it keeps the JSON valid.
        var legacy = string.Join('\n',
            manifestText.Split('\n').Where(l => !l.Contains("confirmFullScans")));
        Assert.DoesNotContain("confirmFullScans", legacy);
        await File.WriteAllTextAsync(Path.Combine(dir, "project.json"), legacy);

        var legacyOpened = await store.OpenAsync(dir, CancellationToken.None);
        Assert.True(legacyOpened.Manifest.Connections.Single().ConfirmFullScans);
        Assert.True(new ConnectionInfo { Id = Guid.NewGuid(), Name = "n", ProviderId = "postgres" }.ConfirmFullScans);
    }

    /// <summary>
    /// The AWS Session Manager tunnel travels in <c>project.json</c> — all four values, the optional ones as
    /// they were left — and a project that never had one opens with none: an older project must not gain a
    /// route it never named.
    /// </summary>
    [Fact]
    public async Task AwsTunnel_round_trips_and_is_null_for_a_project_without_one()
    {
        var dir = Path.Combine(_root, "awsproj");
        var store = new JsonProjectStore();
        var created = await store.CreateAsync(dir, "Aws", CancellationToken.None);
        var full = new AwsTunnel
        {
            Profile = "prod-admin",
            Region = "eu-west-1",
            BastionName = "db-bastion",
            BastionEnvironment = "prod",
        };
        var minimal = new AwsTunnel { Profile = "dev", BastionName = "dev-bastion" };
        var lookedUp = new AwsTunnel { Profile = "dev", BastionName = "dev-bastion", HostIsNameTag = true };
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "looked up",
            ProviderId = "sqlserver",
            Host = "db-server",
            Port = 1433,
            Database = "app",
            User = "svc",
            AwsTunnel = lookedUp,
        });
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "full",
            ProviderId = "postgres",
            Host = "db.internal",
            Port = 5432,
            Database = "app",
            User = "svc",
            AwsTunnel = full,
        });
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "minimal",
            ProviderId = "sqlserver",
            Host = "10.0.0.5",
            Port = 1433,
            Database = "app",
            User = "svc",
            AwsTunnel = minimal,
        });
        created.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "direct",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
        });
        await store.SaveAsync(created, CancellationToken.None);

        var reopened = await store.OpenAsync(dir, CancellationToken.None);
        var byName = reopened.Manifest.Connections.ToDictionary(c => c.Name);
        Assert.Equal(full, byName["full"].AwsTunnel);
        Assert.Equal(minimal, byName["minimal"].AwsTunnel);
        Assert.False(byName["minimal"].AwsTunnel!.HostIsNameTag);
        Assert.Equal(lookedUp, byName["looked up"].AwsTunnel);
        Assert.True(byName["looked up"].AwsTunnel!.HostIsNameTag);
        Assert.Null(byName["minimal"].AwsTunnel!.Region);
        Assert.Null(byName["minimal"].AwsTunnel!.BastionEnvironment);
        Assert.Null(byName["direct"].AwsTunnel);
        Assert.Null(byName["full"].SshTunnel);

        // A tunnel saved before HostIsNameTag existed: it loads with the lookup off, Host used as written.
        var savedPath = Path.Combine(dir, "project.json");
        var saved = await File.ReadAllTextAsync(savedPath);
        Assert.Matches(@"""hostIsNameTag"":\s*true", saved);
        var older = System.Text.RegularExpressions.Regex.Replace(saved, @",\s*""hostIsNameTag"":\s*(true|false)", "");
        Assert.DoesNotContain("hostIsNameTag", older);
        await File.WriteAllTextAsync(savedPath, older);
        var olderTunnels = (await store.OpenAsync(dir, CancellationToken.None)).Manifest.Connections
            .Where(c => c.AwsTunnel is not null).ToList();
        Assert.Equal(3, olderTunnels.Count);
        Assert.All(olderTunnels, c => Assert.False(c.AwsTunnel!.HostIsNameTag));

        // A manifest that has never heard of the property: every line naming it is dropped from a project
        // whose only connection has none.
        var legacyDir = Path.Combine(_root, "awslegacy");
        var legacyProject = await store.CreateAsync(legacyDir, "Legacy", CancellationToken.None);
        legacyProject.Manifest.Connections.Add(new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "old",
            ProviderId = "postgres",
            Host = "db",
            Database = "app",
            User = "svc",
        });
        await store.SaveAsync(legacyProject, CancellationToken.None);
        var manifestPath = Path.Combine(legacyDir, "project.json");
        var legacy = string.Join('\n',
            (await File.ReadAllTextAsync(manifestPath)).Split('\n').Where(l => !l.Contains("awsTunnel")));
        Assert.DoesNotContain("awsTunnel", legacy);
        await File.WriteAllTextAsync(manifestPath, legacy);

        var legacyOpened = await store.OpenAsync(legacyDir, CancellationToken.None);
        Assert.Null(legacyOpened.Manifest.Connections.Single().AwsTunnel);
    }

    [Fact]
    public async Task Session_round_trips_scratch_name_and_side_pane_state()
    {
        var dir = Path.Combine(_root, "paneproj");
        Directory.CreateDirectory(dir);
        var store = new JsonSessionStore();
        var connId = Guid.NewGuid();

        var state = new SessionState
        {
            ActiveConnectionId = connId,
            OpenEditors = { new OpenEditor { ScratchText = "select 1", ScratchName = "My scratch", ConnectionId = connId } },
            SidePaneOpen = false,
            SidePaneWidth = 320,
            ResultsViewMode = ResultsViewMode.Tabbed,
        };
        await store.SaveAsync(dir, state, CancellationToken.None);

        var loaded = await store.LoadAsync(dir, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("My scratch", loaded!.OpenEditors[0].ScratchName);
        Assert.Equal(connId, loaded.OpenEditors[0].ConnectionId);
        Assert.False(loaded.SidePaneOpen);
        Assert.Equal(320, loaded.SidePaneWidth);
        Assert.Equal(ResultsViewMode.Tabbed, loaded.ResultsViewMode);
    }

    [Fact]
    public async Task Session_side_pane_defaults_to_open_when_absent()
    {
        var dir = Path.Combine(_root, "legacyproj");
        Directory.CreateDirectory(Path.Combine(dir, ".bearing"));
        // A legacy session.json predating the side-pane fields.
        await File.WriteAllTextAsync(Path.Combine(dir, ".bearing", "session.json"),
            "{ \"openEditors\": [ { \"scratchText\": \"select 1\" } ] }");

        var loaded = await new JsonSessionStore().LoadAsync(dir, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.True(loaded!.SidePaneOpen);   // default
        Assert.Equal(260, loaded.SidePaneWidth);
        Assert.Equal(ResultsViewMode.Stacked, loaded.ResultsViewMode); // default
        Assert.Null(loaded.OpenEditors[0].ScratchName);
    }

    [Fact]
    public async Task Session_round_trips_open_editors_and_active_connection()
    {
        var dir = Path.Combine(_root, "proj2");
        Directory.CreateDirectory(dir);
        var store = new JsonSessionStore();
        var connId = Guid.NewGuid();

        Assert.Null(await store.LoadAsync(dir, CancellationToken.None)); // nothing yet

        var state = new SessionState
        {
            ActiveConnectionId = connId,
            OpenEditors =
            {
                new OpenEditor { ScriptPath = "scripts/daily.sql", CaretOffset = 42, ConnectionId = connId },
                new OpenEditor { ScratchText = "select 1", CaretOffset = 8, ConnectionId = connId },
            },
        };
        await store.SaveAsync(dir, state, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(dir, ".bearing", "session.json")));

        var loaded = await store.LoadAsync(dir, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal(connId, loaded!.ActiveConnectionId);
        Assert.Equal(2, loaded.OpenEditors.Count);
        Assert.Equal("scripts/daily.sql", loaded.OpenEditors[0].ScriptPath);
        Assert.Equal("select 1", loaded.OpenEditors[1].ScratchText);
    }

    [Fact]
    public async Task Recent_projects_are_most_recent_first_and_deduped()
    {
        var recent = new FileRecentProjects(Path.Combine(_root, "recent.json"));
        await recent.AddAsync("/a/one", CancellationToken.None);
        await recent.AddAsync("/a/two", CancellationToken.None);
        await recent.AddAsync("/a/one", CancellationToken.None); // re-add moves to front

        var list = await recent.ListAsync(CancellationToken.None);
        Assert.Equal(new[] { Path.GetFullPath("/a/one"), Path.GetFullPath("/a/two") }, list);
    }

    [Fact]
    public async Task With_no_keychain_nothing_is_stored_anywhere()
    {
        // The file fallback this replaced wrote base64 under the data dir; the store now keeps nothing at
        // all, so there is no file to find, rotate, or lock down. See SecretStorePolicyTests for the policy.
        var store = new NoSecretStore("secret-tool not found");
        var id = Guid.NewGuid();

        Assert.False(store.IsSecure);
        await Assert.ThrowsAsync<SecretStorageRefusedException>(
            () => store.SetPasswordAsync(id, "s3cr3t!", CancellationToken.None));

        Assert.Null(await store.GetPasswordAsync(id, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_root, "secrets")));
    }

    // The OS keychain round-trip lives in PlatformKeychainTests, which runs it against whichever real
    // credential store the host has (libsecret / Credential Manager / login keychain).
}
