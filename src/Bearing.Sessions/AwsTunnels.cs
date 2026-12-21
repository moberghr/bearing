using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using DbConnectionInfo = Bearing.Core.Data.ConnectionInfo;

namespace Bearing.Sessions;

/// <summary>
/// Opens AWS Session Manager port-forwarding sessions for connections with an <see cref="AwsTunnel"/>: finds the
/// bastion instance by its tags, has the user's <c>aws</c> CLI start
/// <c>AWS-StartPortForwardingSessionToRemoteHost</c>, and hands back the loopback port the Session Manager plugin
/// opened. The sibling of <see cref="SshTunnels"/>, and like it part of the one connect recipe (§2.6) — no host
/// decides whether a session, a retry or a login happens.
/// <para>
/// <b>Sharing.</b> One session process tree per (connection, route, target host, target port), counted: every
/// pool of that connection and its schema reader lease the same port, and the last lease released ends the
/// tree. First opens for one key queue, so one lookup, one login and one session serve them all.
/// </para>
/// <para>
/// <b>A Host that is a Name tag</b> (<see cref="AwsTunnel.HostIsNameTag"/>) is looked up at every session start
/// — the first attempt, the retry, the dialog's Test, a new session after the last lease ended — and the session
/// forwards to the one running instance's private IPv4 address. Nothing of it is kept: a stale address is not
/// seen when a session starts, so one cached for the process would stick. Sessions are still shared by the tag,
/// so a server replaced while one is live is reached again only after that session ends (Reconnect).
/// </para>
/// <para>
/// <b>Sign-in.</b> No Bearing code reads, stores or logs an AWS secret here — the <c>aws</c> process resolves
/// the profile itself (§1.9c). When a start fails and AWS refuses the profile's identity, a profile with SSO
/// settings gets one <c>aws sso login</c> (the CLI opens the browser) and one retry; a profile without any is
/// told its credentials were refused. An automatic connect never opens the browser within
/// <see cref="LoginCooldown"/> of a failed login for that profile; a connect the user asked for does.
/// Sign-in sentences are built from the profile name alone.
/// </para>
/// <para>
/// <b>A session that ends on its own</b> is reported through <see cref="ITunnelHandle.WhenLost"/> and is not a
/// failure (<see cref="ITunnelHandle.LossIsFailure"/> false): the service ends idle sessions by design. Ending
/// one here never runs those handlers. Bearing never calls <c>terminate-session</c>: the process tree is
/// killed, and the service drops its record of the session on its own clock (measured: still listed 2.5
/// minutes after the kill).
/// </para>
/// </summary>
public sealed class AwsTunnels
{
    /// <summary>How long after a failed <c>aws sso login</c> an automatic connect runs none for that profile.</summary>
    public static readonly TimeSpan LoginCooldown = TimeSpan.FromMinutes(5);

    /// <summary>What makes a Host unusable as an EC2 Name tag (<see cref="AwsTunnel.HostIsNameTag"/>).</summary>
    public enum NameTagFlaw
    {
        /// <summary>There is no tag to ask for.</summary>
        Blank,

        /// <summary>The CLI's filter syntax separates values at a comma (measured), so two tags would be asked
        /// for and an instance carrying either could be the answer.</summary>
        Comma,
    }

    /// <summary>
    /// Why <paramref name="host"/> cannot be asked for as an EC2 Name tag, or null when it can. The one copy of
    /// the rule: the dialog says it before a save and the connect recipe refuses it before any <c>aws</c> call,
    /// each in its own sentence — so a tag the dialog accepts is never one the connect refuses.
    /// </summary>
    public static NameTagFlaw? FlawInNameTag(string? host)
        => string.IsNullOrWhiteSpace(host) ? NameTagFlaw.Blank
           : host.Contains(',') ? NameTagFlaw.Comma
           : null;

    private readonly IAwsCli _cli;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<int> _freePort;
    private readonly object _gate = new();
    private readonly Dictionary<BastionKey, string> _bastions = new();
    private readonly Dictionary<SessionId, SharedAwsSession> _sessions = new();
    private readonly ConcurrentDictionary<SessionId, SemaphoreSlim> _opening = new();
    private readonly SemaphoreSlim _login = new(1, 1);
    private readonly Dictionary<string, int> _loginsDone = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _stampsInMemory = new(StringComparer.Ordinal);

    public AwsTunnels(Func<DateTimeOffset>? now = null) : this(new AwsCli(), now)
    {
    }

    /// <summary>For tests: every CLI call goes to <paramref name="cli"/>, a hand-rolled fake (§4.1).</summary>
    internal AwsTunnels(IAwsCli cli, Func<DateTimeOffset>? now = null, Func<int>? freePort = null)
    {
        _cli = cli;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _freePort = freePort ?? FreeLoopbackPort;
    }

    /// <summary>Where failed-login stamps are kept, so the app and the <c>bearing</c> command honour each
    /// other's. Each host sets it; while it is null the stamps live in this object only (tests, a host with no
    /// data directory).</summary>
    public IAwsLoginCooldown? Cooldown { get; set; }

    /// <summary>Where the "AWS login needed" notice goes — the status line in the app, stderr in the command.
    /// Called on the connecting thread; must not throw.</summary>
    public Action<string>? Notice { get; set; }

    /// <summary>Where <c>aws sso login</c>'s own lines go (already scrubbed): the URL and code it prints when
    /// no browser can open. Set by the <c>bearing</c> command (stderr); the app leaves it null and shows only
    /// <see cref="Notice"/>.</summary>
    public Action<string>? LoginOutput { get; set; }

    /// <summary>Shared sessions open now, for tests: one per connection, route and target.</summary>
    internal int OpenSessionCount
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>
    /// Open — or share — a session forwarding a loopback port to <paramref name="targetHost"/>:
    /// <paramref name="targetPort"/>, the server as the bastion sees it. Throws
    /// <see cref="ConnectionFailedException"/> naming the AWS leg on any failure; a cancel is an
    /// <see cref="OperationCanceledException"/>, as for every other connect step.
    /// </summary>
    /// <param name="userAsked">The user asked for this connect (the dialog's Test, Connect / Reconnect): the
    /// browser may open even inside the cooldown. Everything else — a query run, a tree expand, a warm-up, the
    /// <c>bearing</c> command — is automatic and honours it.</param>
    /// <param name="ownSession">The dialog's Test: a session of its own, never the shared one and never shared
    /// afterwards, ended when the handle is disposed.</param>
    public async Task<AwsTunnelHandle> OpenAsync(DbConnectionInfo info, string targetHost, int targetPort,
        bool userAsked, CancellationToken ct, bool ownSession = false)
    {
        var aws = info.AwsTunnel ?? throw new ArgumentException("Connection has no AWS tunnel.", nameof(info));
        var route = Route.Of(aws);

        if (ownSession)
        {
            return (await StartAsync(info, route, targetHost, targetPort, userAsked, key: null, ct)).Lease();
        }

        var key = new SessionId(info.Id, route, targetHost, targetPort);
        var opening = _opening.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await opening.WaitAsync(ct);
        try
        {
            lock (_gate)
            {
                if (_sessions.TryGetValue(key, out var live) && live.TryAcquire())
                {
                    return live.Lease();
                }
            }
            var started = await StartAsync(info, route, targetHost, targetPort, userAsked, key, ct);
            lock (_gate)
            {
                // A session it replaces (lost a moment ago) has already left the map by itself.
                if (started.IsAlive)
                {
                    _sessions[key] = started;
                }
            }
            return started.Lease();
        }
        finally
        {
            opening.Release();
        }
    }

    /// <summary>One session, started with the one retry spec'd for a failed first attempt. The returned session
    /// holds one lease, for the caller's handle.</summary>
    private async Task<SharedAwsSession> StartAsync(DbConnectionInfo info, Route route, string host, int port,
        bool userAsked, SessionId? key, CancellationToken ct)
    {
        var first = await AttemptAsync(route, host, port, key, ct);
        if (first.Session is not null)
        {
            return first.Session;
        }

        // A failed first attempt: whatever instance id was cached is not trusted again.
        ForgetBastion(route);
        if (IsSettled(first))
        {
            throw Failed(info, Sentence(first, route, host));
        }

        var identity = await _cli.CheckIdentityAsync(route.Tunnel, ct);
        if (identity is not null)
        {
            // A check that could not be run, or that got no answer, says nothing about the login: no network
            // is not an expired session, and must not open the browser or start a cooldown.
            if (identity.Kind is AwsCliProblemKind.CliNotFound or AwsCliProblemKind.ProfileNotFound
                or AwsCliProblemKind.RegionMissing or AwsCliProblemKind.TimedOut)
            {
                throw Failed(info, Sentence(identity, route, "the identity check"));
            }
            // AWS answered and refused the identity. Only a profile with SSO settings can be renewed by signing in.
            if (!await _cli.HasSsoSettingsAsync(route.Profile, ct))
            {
                throw Failed(info,
                    $"AWS refused the credentials of profile '{route.Profile}'. It has no SSO settings, so Bearing "
                    + "cannot renew it by signing in.");
            }
            await LoginAsync(info, route.Profile, userAsked, ct);
        }

        // Identity fine (or just renewed): once more, with a fresh lookup. A second failure is reported as it is.
        var second = await AttemptAsync(route, host, port, key, ct);
        if (second.Session is not null)
        {
            return second.Session;
        }
        ForgetBastion(route);
        throw Failed(info, Sentence(second, route, host));
    }

    /// <summary>Bastion lookup (cached per route for the process), the server lookup when Host is a Name tag
    /// (never cached), a free loopback port, one session start.</summary>
    private async Task<Attempt> AttemptAsync(Route route, string host, int port, SessionId? key, CancellationToken ct)
    {
        string? instance;
        lock (_gate)
        {
            _bastions.TryGetValue(route.Bastion, out instance);
        }
        if (instance is null)
        {
            switch (await _cli.FindBastionAsync(route.Tunnel, ct))
            {
                case BastionLookup.Found found:
                    instance = found.InstanceId;
                    lock (_gate)
                    {
                        _bastions[route.Bastion] = instance;
                    }
                    break;
                case BastionLookup.Failed failed:
                    return new Attempt(null, failed.Problem, AttemptStep.Lookup);
                default:
                    return new Attempt(null, null, AttemptStep.NoBastion);
            }
        }

        // A Host that is a Name tag is looked up now, at every start: nothing an earlier start found is reused.
        var target = host;
        if (route.HostIsNameTag)
        {
            switch (await _cli.FindServerAsync(route.Tunnel, host, ct))
            {
                case ServerLookup.Found found:
                    target = found.Address;
                    break;
                case ServerLookup.Failed failed:
                    return new Attempt(null, failed.Problem, AttemptStep.ServerLookup);
                case ServerLookup.SeveralMatched several:
                    return new Attempt(null, null, AttemptStep.SeveralServers, several.Count);
                case ServerLookup.NoAddress:
                    return new Attempt(null, null, AttemptStep.ServerNoAddress);
                case ServerLookup.NoneMatched:
                    return new Attempt(null, null, AttemptStep.NoServer);
                default:
                    // Every answer has its own arm: one added later must not read as "no instance has the tag".
                    throw new InvalidOperationException("The server lookup gave an answer this version does not know.");
            }
        }

        var localPort = _freePort();
        var process = _cli.StartSession(route.Tunnel, instance, target, port, localPort);
        AwsCliProblem? problem;
        try
        {
            problem = await process.Started.WaitAsync(ct);
        }
        catch
        {
            // Cancelled while it was coming up: the tree goes now, not when someone collects it.
            process.Dispose();
            throw;
        }
        if (problem is not null)
        {
            process.Dispose();
            return new Attempt(null, problem, AttemptStep.Session);
        }
        return new Attempt(new SharedAwsSession(process, localPort, key is null ? null : s => Forget(key, s)), null,
            AttemptStep.Session);
    }

    /// <summary>
    /// One <c>aws sso login</c> at a time in the process. A caller that waited behind a login which succeeded
    /// runs none of its own. A failure stamps the profile's cooldown; a cancel stamps nothing.
    /// </summary>
    private async Task LoginAsync(DbConnectionInfo info, string profile, bool userAsked, CancellationToken ct)
    {
        var seen = LoginsDone(profile);
        await _login.WaitAsync(ct);
        try
        {
            if (LoginsDone(profile) != seen)
            {
                return;
            }
            if (!userAsked && CooldownLeft(profile) is { } left)
            {
                var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
                throw Failed(info,
                    $"AWS login needed for profile '{profile}'. An automatic login failed a moment ago, so Bearing "
                    + $"will not open the browser again for about {minutes} minute{(minutes == 1 ? "" : "s")}. "
                    + $"To sign in now, run: aws sso login --profile {profile}");
            }

            Notice?.Invoke($"AWS login needed for profile '{profile}' — continue in the browser tab that just opened.");
            bool ok;
            try
            {
                ok = await _cli.SsoLoginAsync(profile, LoginOutput, ct);
            }
            catch (OperationCanceledException)
            {
                // Cancelled in Bearing: the existing cancel path, and nothing to hold against the profile.
                throw;
            }
            catch (Exception)
            {
                ok = false;
            }
            if (!ok)
            {
                Stamp(profile);
                throw Failed(info,
                    $"The AWS login for profile '{profile}' did not complete. To sign in, run: "
                    + $"aws sso login --profile {profile}");
            }
            ClearStamp(profile);
            lock (_gate)
            {
                _loginsDone[profile] = seen + 1;
            }
        }
        finally
        {
            _login.Release();
        }
    }

    private int LoginsDone(string profile)
    {
        lock (_gate)
        {
            return _loginsDone.TryGetValue(profile, out var done) ? done : 0;
        }
    }

    /// <summary>What is left of <paramref name="profile"/>'s cooldown, or null when it has none. A stamp in the
    /// future — a clock set back, a hand-edit — is expired, never a cooldown that outlasts its five minutes.</summary>
    private TimeSpan? CooldownLeft(string profile)
    {
        DateTimeOffset? at;
        if (Cooldown is { } store)
        {
            at = store.FailedAt(profile);
        }
        else
        {
            lock (_gate)
            {
                at = _stampsInMemory.TryGetValue(profile, out var kept) ? kept : null;
            }
        }
        if (at is not { } failed)
        {
            return null;
        }
        var age = _now() - failed;
        return age >= TimeSpan.Zero && age < LoginCooldown ? LoginCooldown - age : null;
    }

    private void Stamp(string profile)
    {
        if (Cooldown is { } store)
        {
            store.MarkFailed(profile, _now());
            return;
        }
        lock (_gate)
        {
            _stampsInMemory[profile] = _now();
        }
    }

    private void ClearStamp(string profile)
    {
        if (Cooldown is { } store)
        {
            store.Clear(profile);
            return;
        }
        lock (_gate)
        {
            _stampsInMemory.Remove(profile);
        }
    }

    private void ForgetBastion(Route route)
    {
        lock (_gate)
        {
            _bastions.Remove(route.Bastion);
        }
    }

    /// <summary>A shared session left — lost or ended: out of the map, unless a replacement already took its place.</summary>
    private void Forget(SessionId key, SharedAwsSession session)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(key, out var current) && ReferenceEquals(current, session))
            {
                _sessions.Remove(key);
            }
        }
    }

    /// <summary>A failure another try cannot change, and that says nothing about the login: the CLI or the
    /// plugin is missing, the profile does not exist, no region, or a lookup that answered — with no bastion, or
    /// for a Host that is a Name tag with no server, several, or one without an address. A server lookup whose
    /// call failed is not settled: it is a failed call like any other.</summary>
    private static bool IsSettled(Attempt attempt)
        => attempt.Step is AttemptStep.NoBastion or AttemptStep.NoServer or AttemptStep.SeveralServers
               or AttemptStep.ServerNoAddress
           || attempt.Problem?.Kind is AwsCliProblemKind.CliNotFound or AwsCliProblemKind.PluginNotFound
               or AwsCliProblemKind.ProfileNotFound or AwsCliProblemKind.RegionMissing;

    /// <param name="host">The connection's Host as it was asked for — the tag, when it is looked up.</param>
    private static string Sentence(Attempt attempt, Route route, string host)
        => attempt.Step switch
        {
            AttemptStep.NoBastion => route.Environment is null
                ? $"No running instance has the tag Name={route.Name}."
                : $"No running instance has the tags Name={route.Name} and Environment={route.Environment}.",
            AttemptStep.Lookup => Sentence(attempt.Problem!, route, "the bastion lookup"),
            // The three answers of the server lookup carry no problem: the call worked.
            AttemptStep.NoServer =>
                $"No running instance has the tag Name={host}. Host is looked up as an EC2 Name tag for this connection.",
            AttemptStep.SeveralServers =>
                $"{attempt.Matches} running instances have the tag Name={host}, and Bearing does not pick one. "
                + "Use a Name tag only one running instance has, or turn the lookup off and give the server's address.",
            AttemptStep.ServerNoAddress => $"The running instance with the tag Name={host} has no private IPv4 address.",
            AttemptStep.ServerLookup => Sentence(attempt.Problem!, route, "the server lookup"),
            _ => attempt.Problem!.Kind switch
            {
                AwsCliProblemKind.TimedOut => "The session did not come up within 30 s.",
                AwsCliProblemKind.Other => WithDetail("The session did not start", attempt.Problem.Detail),
                _ => Sentence(attempt.Problem, route, "the session"),
            },
        };

    /// <summary>The sentence for a problem of <paramref name="what"/> ("the bastion lookup"). Only
    /// <see cref="AwsCliProblemKind.Other"/> carries CLI text, and that text arrives scrubbed and without a
    /// session id (<see cref="AwsCliProblem.Detail"/>); every other kind is built from the settings alone.</summary>
    private static string Sentence(AwsCliProblem problem, Route route, string what)
        => problem.Kind switch
        {
            // Said for a CLI that is not there and for one that would not start: which, nobody checked (§1.1).
            AwsCliProblemKind.CliNotFound =>
                "The AWS CLI (the aws command) was not found or could not be started. Bearing needs AWS CLI v2.",
            AwsCliProblemKind.PluginNotFound => "The Session Manager plugin for the AWS CLI is not installed.",
            AwsCliProblemKind.ProfileNotFound => $"There is no AWS profile named '{route.Profile}'.",
            AwsCliProblemKind.RegionMissing =>
                $"Profile '{route.Profile}' has no region. Set Region on the connection's Tunnel tab.",
            AwsCliProblemKind.TimedOut => $"{Capital(what)} did not answer within 30 s.",
            _ => WithDetail($"{Capital(what)} failed", problem.Detail),
        };

    private static string WithDetail(string lead, string? detail)
        => string.IsNullOrWhiteSpace(detail) ? lead + "." : $"{lead}: {detail.Trim()}";

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static ConnectionFailedException Failed(DbConnectionInfo info, string sentence)
        => new($"AWS Session Manager for '{info.Name}': {sentence}");

    private static int FreeLoopbackPort()
    {
        // Picked, released, then handed to the plugin: another process can take it in between. The session
        // then fails to start and the one retry picks another.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private enum AttemptStep
    {
        NoBastion,
        Lookup,

        /// <summary>The server lookup's call failed.</summary>
        ServerLookup,

        /// <summary>The server lookup answered: no running instance carries the tag.</summary>
        NoServer,

        /// <summary>The server lookup answered: more than one does.</summary>
        SeveralServers,

        /// <summary>The server lookup answered: the one that does has no private IPv4 address.</summary>
        ServerNoAddress,
        Session,
    }

    /// <param name="Matches">For <see cref="AttemptStep.SeveralServers"/>, how many instances carry the tag.</param>
    private sealed record Attempt(SharedAwsSession? Session, AwsCliProblem? Problem, AttemptStep Step, int Matches = 0);

    /// <summary>The tunnel's values as they are used: trimmed, a blank optional one as null.</summary>
    private sealed record Route(string Profile, string? Region, string Name, string? Environment, bool HostIsNameTag)
    {
        public static Route Of(AwsTunnel tunnel)
            => new(tunnel.Profile.Trim(), AwsTunnel.Optional(tunnel.Region), tunnel.BastionName.Trim(),
                AwsTunnel.Optional(tunnel.BastionEnvironment), tunnel.HostIsNameTag);

        public AwsTunnel Tunnel => new()
        {
            Profile = Profile,
            Region = Region,
            BastionName = Name,
            BastionEnvironment = Environment,
            HostIsNameTag = HostIsNameTag,
        };

        public BastionKey Bastion => new(Profile, Region, Name, Environment);
    }

    private sealed record BastionKey(string Profile, string? Region, string Name, string? Environment);

    private sealed record SessionId(Guid ConnectionId, Route Route, string Host, int Port);
}

/// <summary>
/// One <c>aws ssm start-session</c> process tree and the leases on it. The last lease released ends the tree —
/// synchronously, before anything is awaited. A tree that ends by itself tells every handle on it
/// (<see cref="ITunnelHandle.WhenLost"/>); one ended here tells nobody.
/// </summary>
internal sealed class SharedAwsSession
{
    private readonly IAwsSession _process;
    private readonly Action<SharedAwsSession>? _left;
    private readonly object _gate = new();
    private readonly List<AwsTunnelHandle> _handles = [];
    private int _leases = 1;
    private bool _ended;
    private bool _lost;

    /// <param name="left">Told once when this session is lost or ended, so its owner forgets it. Null for an
    /// unshared session (the dialog's Test).</param>
    internal SharedAwsSession(IAwsSession process, int port, Action<SharedAwsSession>? left)
    {
        _process = process;
        _left = left;
        Port = port;
        // Our own kill completes Exited too; OnExited tells the two apart by _ended.
        _ = process.Exited.ContinueWith(_ => OnExited(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public int Port { get; }

    public bool IsAlive
    {
        get
        {
            lock (_gate)
            {
                return !_ended && !_lost;
            }
        }
    }

    /// <summary>One more lease, unless the session is over.</summary>
    public bool TryAcquire()
    {
        lock (_gate)
        {
            if (_ended || _lost)
            {
                return false;
            }
            _leases++;
            return true;
        }
    }

    /// <summary>The handle for a lease already taken (the first one comes with the session).</summary>
    public AwsTunnelHandle Lease()
    {
        var handle = new AwsTunnelHandle(this);
        bool lost;
        lock (_gate)
        {
            lost = _lost;
            if (!lost)
            {
                _handles.Add(handle);
            }
        }
        if (lost)
        {
            handle.MarkLost();
        }
        return handle;
    }

    /// <summary>A handle was disposed. The last one ends the tree, here and now.</summary>
    internal void Release(AwsTunnelHandle handle)
    {
        bool end;
        lock (_gate)
        {
            _handles.Remove(handle);
            end = --_leases <= 0 && !_ended;
            if (end)
            {
                _ended = true;
            }
        }
        if (!end)
        {
            return;
        }
        _process.Dispose();
        _left?.Invoke(this);
    }

    private void OnExited()
    {
        AwsTunnelHandle[] handles;
        lock (_gate)
        {
            if (_ended || _lost)
            {
                return;
            }
            _lost = true;
            handles = [.. _handles];
        }
        _left?.Invoke(this);
        // The root is gone; whatever it started may not be.
        _process.Dispose();
        foreach (var handle in handles)
        {
            handle.MarkLost();
        }
    }
}

/// <summary>
/// A lease on an AWS Session Manager session's loopback port. Dispose after the pool that uses it; disposing
/// the last lease kills the session's process tree before returning.
/// </summary>
public sealed class AwsTunnelHandle : ITunnelHandle
{
    private readonly SharedAwsSession _session;
    private readonly object _gate = new();
    private readonly List<Action> _onLost = [];
    private int _disposed;
    private bool _lost;

    internal AwsTunnelHandle(SharedAwsSession session) => _session = session;

    /// <summary>The loopback port the Session Manager plugin listens on (measured: <c>127.0.0.1</c> only).</summary>
    public int LocalPort => _session.Port;

    /// <inheritdoc />
    public TunnelEndpoint Endpoint => new("127.0.0.1", LocalPort);

    /// <inheritdoc />
    public bool IsAlive
    {
        get
        {
            lock (_gate)
            {
                return !_lost && Volatile.Read(ref _disposed) == 0 && _session.IsAlive;
            }
        }
    }

    /// <summary>False: the service ends an idle session by design. The pool is evicted and the connection reads
    /// Disconnected; the next query opens a new session.</summary>
    public bool LossIsFailure => false;

    /// <inheritdoc />
    public void WhenLost(Action onLost)
    {
        lock (_gate)
        {
            if (!_lost)
            {
                _onLost.Add(onLost);
                return;
            }
        }
        onLost();
    }

    internal void MarkLost()
    {
        Action[] handlers;
        lock (_gate)
        {
            if (_lost || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            _lost = true;
            handlers = [.. _onLost];
            _onLost.Clear();
        }
        foreach (var handler in handlers)
        {
            try
            {
                handler();
            }
            catch
            {
                // An owner's cleanup must not take down the thread that noticed the exit.
            }
        }
    }

    /// <summary>Synchronous on purpose: the last lease kills the process tree before this returns, so a caller
    /// that never awaits the result (quit) still leaves no session behind.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        lock (_gate)
        {
            _onLost.Clear();
        }
        _session.Release(this);
        return ValueTask.CompletedTask;
    }
}
