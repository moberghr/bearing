using System.Text.Json;
using System.Text.RegularExpressions;
using Bearing.Persistence;
using Xunit;

namespace Bearing.Persistence.Tests;

/// <summary>
/// The per-machine "this saved password has logged in" record: ids and dates only, survives a restart, and
/// never stops the app — a corrupt or unwritable file degrades to "nothing verified" / "kept for the session".
/// </summary>
public class VerifiedLoginsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-verified", Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_root, "verified-logins.json");

    public VerifiedLoginsStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { } }

    [Fact]
    public void A_mark_survives_a_new_instance_and_a_forget_does_too()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var first = new FileVerifiedLogins(FilePath);
        first.MarkVerified(a);
        first.MarkVerified(b);

        var second = new FileVerifiedLogins(FilePath);
        Assert.True(second.IsVerified(a));
        Assert.True(second.IsVerified(b));
        Assert.False(second.IsVerified(Guid.NewGuid()));

        second.Forget(a);
        var third = new FileVerifiedLogins(FilePath);
        Assert.False(third.IsVerified(a));
        Assert.True(third.IsVerified(b));
    }

    [Fact]
    public void Marking_again_keeps_the_first_date()
    {
        var id = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 3, 4, 23, 30, 0, TimeSpan.Zero);
        var store = new FileVerifiedLogins(FilePath, () => now);
        store.MarkVerified(id);
        now = now.AddDays(40);
        store.MarkVerified(id);

        var written = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath))!;
        Assert.Equal("2026-03-04", written[id.ToString("D")]);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("[1,2,3]")]
    public void A_malformed_file_reads_as_nothing_verified_and_is_still_writable(string content)
    {
        File.WriteAllText(FilePath, content);
        var id = Guid.NewGuid();
        var store = new FileVerifiedLogins(FilePath);
        Assert.False(store.IsVerified(id));

        store.MarkVerified(id);
        Assert.True(new FileVerifiedLogins(FilePath).IsVerified(id));
    }

    [Fact]
    public void Entries_that_are_not_an_id_with_a_date_are_skipped()
    {
        var good = Guid.NewGuid();
        var badValue = Guid.NewGuid();
        var notADate = Guid.NewGuid();
        var notOnTheCalendar = Guid.NewGuid();
        File.WriteAllText(FilePath,
            $"{{\"{good}\": \"2026-01-02\", \"not-a-guid\": \"2026-01-02\", \"{badValue}\": true, "
            + $"\"{notADate}\": \"yesterday\", \"{notOnTheCalendar}\": \"2026-13-45\"}}");

        var store = new FileVerifiedLogins(FilePath);
        Assert.True(store.IsVerified(good));
        Assert.False(store.IsVerified(badValue));
        Assert.False(store.IsVerified(notADate));
        Assert.False(store.IsVerified(notOnTheCalendar));
    }

    [Fact]
    public void An_unwritable_path_keeps_the_mark_for_the_session_and_says_so()
    {
        // The parent "directory" is a regular file, so neither the directory nor the file can be created.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "x");
        var store = new FileVerifiedLogins(Path.Combine(blocker, "verified-logins.json"));
        var said = new List<string>();
        store.WriteFailed = said.Add;

        var id = Guid.NewGuid();
        store.MarkVerified(id);   // must not throw
        Assert.True(store.IsVerified(id));
        Assert.Single(said);
        Assert.StartsWith("Could not save the record of verified logins", said[0]);

        store.MarkVerified(id);   // already recorded in memory: no second write, no second sentence
        Assert.Single(said);

        store.Forget(id);
        Assert.False(store.IsVerified(id));
        Assert.Equal(2, said.Count);
    }

    [Fact]
    public void Nothing_is_written_when_nothing_changed()
    {
        var store = new FileVerifiedLogins(FilePath);
        store.Forget(Guid.NewGuid());
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void The_file_holds_ids_and_dates_only()
    {
        var store = new FileVerifiedLogins(FilePath);
        for (var i = 0; i < 3; i++) store.MarkVerified(Guid.NewGuid());

        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        var count = 0;
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            count++;
            Assert.True(Guid.TryParse(p.Name, out _));
            Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2}$"), p.Value.GetString());
        }
        Assert.Equal(3, count);
    }
}
