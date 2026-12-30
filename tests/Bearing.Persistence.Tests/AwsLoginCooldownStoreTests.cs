using System.Text.Json;
using Bearing.Persistence;
using Xunit;

namespace Bearing.Persistence.Tests;

/// <summary>
/// The "an automatic AWS login failed at this time" record: profile names and times only, shared by the app and
/// every <c>bearing</c> run — so nothing read from the file is kept — and never a reason for the app to stop.
/// </summary>
public class AwsLoginCooldownStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 20, 9, 30, 15, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-cooldown", Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_root, "aws-login-cooldown.json");

    public AwsLoginCooldownStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { } }

    [Fact]
    public void A_stamp_is_read_back_and_a_clear_removes_it()
    {
        var store = new FileAwsLoginCooldown(FilePath);
        Assert.Null(store.FailedAt("prod"));

        store.MarkFailed("prod", At);
        Assert.Equal(At, store.FailedAt("prod"));
        Assert.Null(store.FailedAt("Prod"));    // profile names are compared as written
        Assert.Null(store.FailedAt("other"));

        store.Clear("prod");
        Assert.Null(store.FailedAt("prod"));
    }

    [Fact]
    public void A_stamp_given_with_an_offset_is_kept_as_the_same_instant()
    {
        var store = new FileAwsLoginCooldown(FilePath);
        store.MarkFailed("prod", new DateTimeOffset(2026, 12, 20, 11, 30, 15, TimeSpan.FromHours(2)));

        Assert.Equal(At, new FileAwsLoginCooldown(FilePath).FailedAt("prod"));
    }

    /// <summary>The app and a <c>bearing</c> run are both alive: what one writes after the other was built must
    /// still be what the other answers. A map read once would fail every line of this.</summary>
    [Fact]
    public void A_second_instance_sees_what_the_first_wrote_and_cleared_after_both_were_built()
    {
        var app = new FileAwsLoginCooldown(FilePath);
        var command = new FileAwsLoginCooldown(FilePath);
        Assert.Null(command.FailedAt("prod"));    // has now read the (missing) file once

        app.MarkFailed("prod", At);
        Assert.Equal(At, command.FailedAt("prod"));

        app.Clear("prod");
        Assert.Null(command.FailedAt("prod"));
    }

    /// <summary>A write changes its own profile's entry and nothing else — it must not put back the file as this
    /// instance last saw it.</summary>
    [Fact]
    public void A_write_by_one_instance_keeps_the_entry_another_wrote_for_another_profile()
    {
        var app = new FileAwsLoginCooldown(FilePath);
        var command = new FileAwsLoginCooldown(FilePath);
        Assert.Null(app.FailedAt("staging"));

        command.MarkFailed("staging", At);
        app.MarkFailed("prod", At.AddMinutes(1));

        Assert.Equal(At, app.FailedAt("staging"));
        Assert.Equal(At.AddMinutes(1), command.FailedAt("prod"));

        // …and a clear by one does not bring back what the other cleared since.
        command.Clear("staging");
        app.Clear("prod");
        Assert.Null(new FileAwsLoginCooldown(FilePath).FailedAt("staging"));
        Assert.Null(new FileAwsLoginCooldown(FilePath).FailedAt("prod"));
    }

    [Fact]
    public void The_file_holds_profile_names_and_times_and_nothing_else()
    {
        var store = new FileAwsLoginCooldown(FilePath);
        store.MarkFailed("prod", At);
        store.MarkFailed("staging", At.AddSeconds(5));

        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        var entries = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        Assert.Equal(["prod", "staging"], entries.Keys.Order());
        Assert.Equal("2026-12-20T09:30:15.0000000Z", entries["prod"]);
        Assert.Equal("2026-12-20T09:30:20.0000000Z", entries["staging"]);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[\"prod\"]")]
    [InlineData("{\"prod\": 5, \"staging\": \"yesterday afternoon\", \"dev\": null}")]
    public void An_unreadable_file_or_entry_reads_as_no_stamp(string content)
    {
        File.WriteAllText(FilePath, content);
        var store = new FileAwsLoginCooldown(FilePath);

        Assert.Null(store.FailedAt("prod"));
        Assert.Null(store.FailedAt("staging"));
        Assert.Null(store.FailedAt("dev"));

        // …and the next stamp is written over it, not refused because of it.
        store.MarkFailed("prod", At);
        Assert.Equal(At, new FileAwsLoginCooldown(FilePath).FailedAt("prod"));
    }

    [Fact]
    public void A_stamp_that_cannot_be_written_does_not_throw_and_is_still_honoured_by_this_process()
    {
        // The parent "directory" is a regular file, so neither the directory nor the file can be created.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "x");
        var store = new FileAwsLoginCooldown(Path.Combine(blocker, "aws-login-cooldown.json"));

        store.MarkFailed("prod", At);    // must not throw
        Assert.Equal(At, store.FailedAt("prod"));

        store.Clear("prod");             // must not throw either
        Assert.Null(store.FailedAt("prod"));
    }

    /// <summary>The file already holds an older stamp and the newer one cannot be written (the temporary file's
    /// name is taken by a directory): this process must answer with the newer one, not the one it can still read.</summary>
    [Fact]
    public void A_newer_stamp_that_cannot_be_written_is_not_hidden_by_the_older_one_in_the_file()
    {
        var store = new FileAwsLoginCooldown(FilePath);
        store.MarkFailed("prod", At);
        Directory.CreateDirectory($"{FilePath}.{Environment.ProcessId}.tmp");

        store.MarkFailed("prod", At.AddMinutes(10));

        Assert.Equal(At.AddMinutes(10), store.FailedAt("prod"));
        Assert.Equal(At, new FileAwsLoginCooldown(FilePath).FailedAt("prod"));   // the file itself was not changed

        // …and the other way round: once the file holds a later stamp (another host wrote it), that one wins
        // over what this process kept in memory.
        Directory.Delete($"{FilePath}.{Environment.ProcessId}.tmp");
        new FileAwsLoginCooldown(FilePath).MarkFailed("prod", At.AddMinutes(20));
        Assert.Equal(At.AddMinutes(20), store.FailedAt("prod"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_profile_is_never_stamped(string profile)
    {
        var store = new FileAwsLoginCooldown(FilePath);
        store.MarkFailed(profile, At);
        store.Clear(profile);

        Assert.Null(store.FailedAt(profile));
        Assert.False(File.Exists(FilePath));
    }
}
