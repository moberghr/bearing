using Bearing.Persistence;
using Xunit;

namespace Bearing.Persistence.Tests;

/// <summary>
/// The pipe `bearing file.sql` reaches an open window through. Each test listens on its own name, so they
/// neither meet each other nor a Bearing running on the machine.
/// </summary>
public class ScriptOpenChannelTests
{
    private static string UniqueName() => "bearing-test-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task A_listening_window_receives_the_paths_in_order_and_says_it_took_them()
    {
        var name = UniqueName();
        var received = new TaskCompletionSource<IReadOnlyList<string>>();
        await using var listener = ScriptOpenChannel.Listen(request => received.TrySetResult(request.Paths), name);
        Assert.NotNull(listener);

        var sent = await ScriptOpenChannel.TrySendAsync(["/tmp/a b.sql", "/tmp/č.sql"], name);

        Assert.True(sent);
        Assert.Equal(["/tmp/a b.sql", "/tmp/č.sql"], await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task It_keeps_listening_after_a_request()
    {
        var name = UniqueName();
        var count = 0;
        await using var listener = ScriptOpenChannel.Listen(_ => Interlocked.Increment(ref count), name);

        Assert.True(await ScriptOpenChannel.TrySendAsync(["/tmp/1.sql"], name));
        Assert.True(await ScriptOpenChannel.TrySendAsync(["/tmp/2.sql"], name));
        Assert.Equal(2, count);
    }

    /// <summary>The ordinary case of the app not being open — the caller starts one.</summary>
    [Fact]
    public async Task Nobody_listening_is_a_quick_no_not_an_exception()
    {
        var started = DateTime.UtcNow;

        Assert.False(await ScriptOpenChannel.TrySendAsync(["/tmp/a.sql"], UniqueName()));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    /// <summary>A window that quit leaves the name free for the next one (on Unix, its socket file).</summary>
    [Fact]
    public async Task A_stopped_listener_gives_the_name_back()
    {
        var name = UniqueName();
        await (ScriptOpenChannel.Listen(_ => { }, name)!).DisposeAsync();
        Assert.False(await ScriptOpenChannel.TrySendAsync(["/tmp/a.sql"], name));

        var received = new TaskCompletionSource<IReadOnlyList<string>>();
        await using var again = ScriptOpenChannel.Listen(request => received.TrySetResult(request.Paths), name);
        Assert.NotNull(again);
        Assert.True(await ScriptOpenChannel.TrySendAsync(["/tmp/a.sql"], name));
    }

    [Fact]
    public async Task A_path_with_a_line_break_is_not_sent_at_all()
    {
        var name = UniqueName();
        var called = false;
        await using var listener = ScriptOpenChannel.Listen(_ => called = true, name);

        Assert.False(await ScriptOpenChannel.TrySendAsync(["/tmp/a\n/etc/b.sql"], name));
        Assert.False(called);
    }

    // ---- a request naming a connection (version 2) -----------------------------------------------

    [Fact]
    public async Task A_connection_and_database_reach_the_window_with_the_paths()
    {
        var name = UniqueName();
        var received = new TaskCompletionSource<ScriptOpenRequest>();
        await using var listener = ScriptOpenChannel.Listen(request => received.TrySetResult(request), name);

        var delivery = await ScriptOpenChannel.SendAsync(
            new ScriptOpenRequest(["/tmp/a.sql", "/tmp/b.sql"], "Prod (EU)", "analytics"), name);

        Assert.Equal(ScriptOpenChannel.Delivery.Accepted, delivery);
        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["/tmp/a.sql", "/tmp/b.sql"], got.Paths);
        Assert.Equal("Prod (EU)", got.Connection);
        Assert.Equal("analytics", got.Database);
    }

    [Fact]
    public async Task A_connection_without_a_database_arrives_as_no_database_not_an_empty_one()
    {
        var name = UniqueName();
        var received = new TaskCompletionSource<ScriptOpenRequest>();
        await using var listener = ScriptOpenChannel.Listen(request => received.TrySetResult(request), name);

        await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], "prod"), name);

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("prod", got.Connection);
        Assert.Null(got.Database);
    }

    /// <summary>The wire shape, pinned: an older window keeps getting version 1 for a plain open, and only a
    /// request naming a connection uses version 2.</summary>
    [Fact]
    public void Only_a_request_naming_a_connection_is_version_two()
    {
        Assert.Equal(["bearing-open 1", "/tmp/a.sql", ""],
                     ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"])));
        Assert.Equal(["bearing-open 2", "prod", "", "/tmp/a.sql", ""],
                     ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], "prod")));
        Assert.Equal(["bearing-open 2", "prod", "db", "/tmp/a.sql", ""],
                     ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], "prod", "db")));
        // A database alone is still version 2 — a version 1 window would open the script and drop it.
        Assert.Equal(["bearing-open 2", "", "db", "/tmp/a.sql", ""],
                     ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], null, "db")));
    }

    [Fact]
    public async Task A_database_without_a_connection_reaches_the_window_as_no_connection()
    {
        var name = UniqueName();
        var received = new TaskCompletionSource<ScriptOpenRequest>();
        await using var listener = ScriptOpenChannel.Listen(request => received.TrySetResult(request), name);

        Assert.Equal(ScriptOpenChannel.Delivery.Accepted,
                     await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], null, "staging"), name));

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["/tmp/a.sql"], got.Paths);
        Assert.Null(got.Connection);
        Assert.Equal("staging", got.Database);
    }

    [Fact]
    public void A_name_with_a_line_break_or_an_empty_name_is_not_sendable()
    {
        Assert.Null(ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], "pr\nod")));
        Assert.Null(ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], "prod", "d\rb")));
        Assert.Null(ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], "")));
        Assert.Null(ScriptOpenChannel.Encode(new ScriptOpenRequest(["/tmp/a.sql"], null, "")));
    }

    /// <summary>The window an older v1-only listener would be is played elsewhere; this is the other half: a
    /// database-only request is refused by it too, never half-opened.</summary>
    [Fact]
    public async Task A_window_that_only_knows_version_one_takes_no_database_only_request()
    {
        var name = UniqueName();
        using var server = new System.IO.Pipes.NamedPipeServerStream(
            name, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var oldWindow = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, leaveOpen: true);
            if (await reader.ReadLineAsync() != "bearing-open 1") server.Disconnect();
        });

        Assert.Equal(ScriptOpenChannel.Delivery.NotAccepted,
                     await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], null, "db"), name));
        await oldWindow.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Nobody_listening_is_no_window_and_an_unsendable_request_is_never_sent()
    {
        Assert.Equal(ScriptOpenChannel.Delivery.NoWindow,
                     await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], "prod"), UniqueName()));

        var name = UniqueName();
        var called = false;
        await using var listener = ScriptOpenChannel.Listen(_ => called = true, name);
        Assert.Equal(ScriptOpenChannel.Delivery.Unsendable,
                     await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], "a\nb"), name));
        Assert.False(called);
    }

    /// <summary>
    /// A window that predates version 2, played by a server that does exactly what the version 1 listener did:
    /// read the hello, find it is not its own, and hang up. The request is told apart from "no window", so the
    /// command can say so instead of starting a second window on the same project.
    /// </summary>
    [Fact]
    public async Task A_window_that_only_knows_version_one_takes_nothing_and_is_not_mistaken_for_no_window()
    {
        var name = UniqueName();
        var firstLine = new TaskCompletionSource<string?>();
        using var server = new System.IO.Pipes.NamedPipeServerStream(
            name, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var oldWindow = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, leaveOpen: true);
            var hello = await reader.ReadLineAsync();
            firstLine.TrySetResult(hello);
            if (hello != "bearing-open 1") server.Disconnect();
        });

        var delivery = await ScriptOpenChannel.SendAsync(new ScriptOpenRequest(["/tmp/a.sql"], "prod"), name);

        Assert.Equal(ScriptOpenChannel.Delivery.NotAccepted, delivery);
        Assert.Equal("bearing-open 2", await firstLine.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await oldWindow.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>A dev profile, a redirected data directory and another user each get their own window.</summary>
    [Fact]
    public void The_name_follows_the_data_directory()
    {
        Assert.Equal(ScriptOpenChannel.NameFor("/home/u/.local/share/bearing"),
                     ScriptOpenChannel.NameFor("/home/u/.local/share/bearing"));
        Assert.NotEqual(ScriptOpenChannel.NameFor("/home/u/.local/share/bearing"),
                        ScriptOpenChannel.NameFor("/home/u/.local/share/bearing-dev"));
        Assert.NotEqual(ScriptOpenChannel.NameFor("/home/u/.local/share/bearing"),
                        ScriptOpenChannel.NameFor("/home/v/.local/share/bearing"));
        Assert.True(ScriptOpenChannel.NameFor("/x").Length <= 30);
    }
}
