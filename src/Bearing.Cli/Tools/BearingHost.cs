using System.Diagnostics;
using System.Runtime.CompilerServices;
using Bearing.Core.Data;
using Bearing.Core.Logging;
using Bearing.Core.Schema;
using Bearing.Core.Workspace;
using Bearing.Sessions;
using Bearing.Results;
using Bearing.Sql;

namespace Bearing.Cli.Tools;

/// <summary>
/// The four tools against a real project: its connections, their pools, and their catalogs.
/// <para>
/// <b>The manifest is re-read on every call.</b> A project file is small and a tool call is a human-paced
/// event, so the cost is nothing — and it is what makes the gate revocable: un-expose a connection in
/// Bearing and the next call from an agent that has been running for an hour already sees it gone. A cached
/// manifest would keep serving a connection whose owner had just withdrawn it, which is the one way this
/// gate could fail quietly.
/// </para>
/// </summary>
public sealed class BearingHost(
    IProjectStore projects,
    string projectDirectory,
    IProviderRegistry providers,
    IConnectionSessionManager sessions,
    IQueryLog? log = null) : IBearingHost
{
    public async Task<ICliResponse> ListConnectionsAsync(CancellationToken ct)
    {
        var project = await OpenProjectAsync(ct).ConfigureAwait(false);
        var all = project.Manifest.Connections;

        var connections = new List<ExposedConnection>();
        foreach (var saved in all.Where(ExternalAccessPolicy.IsExposed))
        {
            var unavailable = ExternalAccessPolicy.UnavailableReason(saved);

            // Nothing about where the server is, who it authenticates as, or what it is called there —
            // §1.11. The environment label is the exception, and deliberately: it is the user's own word
            // for how dangerous this connection is, and a caller that knows it is pointed at production
            // behaves better than one that does not.
            connections.Add(new ExposedConnection(
                saved.Name,
                EngineName(saved),
                // The access level as a sentence rather than the enum's spelling: it is read by a caller,
                // and "read-only" is the fact, while "ReadOnly" is our identifier for it.
                Access: "read-only",
                Available: unavailable is null)
            {
                Environment = string.IsNullOrWhiteSpace(saved.Environment) ? null : saved.Environment,
                UnavailableReason = unavailable,
            });
        }

        return new ConnectionsResponse(connections)
        {
            Project = new ProjectSummary(project.Manifest.Name, project.Directory),
            NotExposed = all.Where(c => !ExternalAccessPolicy.IsExposed(c)).Select(c => c.Name).ToList(),
        };
    }

    public async Task<ICliResponse> ListTablesAsync(string connection, string? schema, CancellationToken ct)
    {
        var info = await ResolveAsync(connection, ct).ConfigureAwait(false);
        using var lease = await ConnectAsync(info, ct).ConfigureAwait(false);
        var snapshot = await SnapshotAsync(info, lease.Session, ct).ConfigureAwait(false);

        return SchemaCatalog.Tables(snapshot, schema);
    }

    public async Task<ICliResponse> DescribeTableAsync(string connection, string table, CancellationToken ct)
    {
        var info = await ResolveAsync(connection, ct).ConfigureAwait(false);
        using var lease = await ConnectAsync(info, ct).ConfigureAwait(false);
        var snapshot = await SnapshotAsync(info, lease.Session, ct).ConfigureAwait(false);

        var (schema, name) = SplitQualified(table);
        // A dot is also just a character in a name: DynamoDB allows one in a table name (`app.orders`) and has no
        // schemas to qualify with. When the split names nothing, the whole name is tried as one unqualified name
        // before giving up — never instead of the split, which stays the reading on every engine with schemas.
        var found = snapshot.ResolveTable(schema, name)
            ?? (schema is null ? null : snapshot.ResolveTable(null, Unsplit(table)))
            ?? throw new CommandFailure(
                $"'{table}' is not a table or view on '{info.Name}'. "
                + $"Run `bearing {Commands.Tables} {info.Name}` to see what is.");

        return SchemaCatalog.Table(snapshot, found);
    }

    public async Task<ICliResponse> QueryAsync(RunRequest request, CancellationToken ct)
    {
        var (info, traits) = await PrepareAsync(request, ct).ConfigureAwait(false);
        var sql = request.Sql;

        // Settled before anything runs. The check has to happen either way, and finding out that .txt is not
        // an export format is worth nothing after a minute of reading rows nobody will now receive.
        var format = request.OutPath is { } outPath
            ? ExportFormats.For(outPath) ?? throw new CommandFailure($"'{outPath}' is not a .csv or .xlsx path.")
            : (ExportFormat?)null;

        using var lease = await ConnectAsync(info, ct).ConfigureAwait(false);

        // One statement written to a CSV is the shape that streams: rows go to the file a batch at a time
        // and the whole result is never in memory at once, which is what makes `--out` safe to point at a
        // table larger than this process. Everything else materialises — a workbook needs every row to build
        // the sheet (XlsxWriter), and a batch returning several grids is not one table anyway.
        //
        // An engine whose reads continue from a server token (DynamoDB) streams the same way, page by page
        // through ExecuteContinuationAsync rather than StreamRowsAsync — see ContinuedRowsAsync.
        var executor = lease.Session.Executor;

        // Every continuation the command ends up holding and will not read on — gathered by the paths below, which
        // hand them out rather than release them, and released here last (ReleaseAsync): on every exit, after the
        // clock has stopped and the log entry (where the path writes one) is written, so the logged duration is the
        // statement's and never the close's, and a streamed file is in place first; and before the lease goes, so
        // the close still has its session.
        var unread = new List<string>();
        try
        {
            if (format == ExportFormat.Csv && traits.Dialect.SplitStatements(sql).Count == 1)
            {
                var first = new FirstPage();
                try
                {
                    var batches = ContinuesByToken(traits)
                        ? ContinuedRowsAsync(executor, sql, Rows(request), first, ct)
                        : executor.StreamRowsAsync(sql, new QueryOptions { MaxRows = Rows(request) }, ct);

                    return await StreamCsvAsync(info, sql, request.OutPath!, batches, first, ct).ConfigureAwait(false);
                }
                finally
                {
                    // The stream has ended by now (the writer disposes it however it stops), and handed its token out.
                    unread.AddRange(first.Unread);
                }
            }

            IReadOnlyList<QueryResult> results;
            var notices = new List<string>();
            var wall = Stopwatch.StartNew();
            try
            {
                var firstPages = await executor
                    .ExecuteAsync(sql, new QueryOptions { MaxRows = Rows(request) }, ct)
                    .ConfigureAwait(false);
                results = Capped(firstPages, Rows(request));

                // What Capped dropped with the rows it trimmed is nobody's to continue any more.
                unread.AddRange(Held(firstPages).Except(Held(results), StringComparer.Ordinal));

                // A plain query answers with the first page and its Truncated flag, as on every engine. An export
                // is the whole answer (unlimited unless capped, §1.11e), so a result that can be continued is
                // followed to its end — or to --max-rows — before anything is written. A plain query reads no
                // further, so what its first pages still hold is released with the rest.
                if (request.OutPath is not null)
                    results = await FollowContinuationsAsync(executor, results, Rows(request), notices, unread, ct)
                        .ConfigureAwait(false);
                else
                    unread.AddRange(Held(results));

                wall.Stop();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CommandFailure)
            {
                throw new CommandFailure($"The query could not be run on '{info.Name}': {SafeErrorText.Of(ex)}");
            }

            Log(info, sql, results, wall.Elapsed);

            if (results.FirstOrDefault(r => !r.Success)?.Error is { } error)
                throw new CommandFailure($"{info.Name}: {error.Message}");

            if (request.OutPath is { } path)
                return Export(
                    results, path, format!.Value, info.Name, ContinuesByToken(traits) ? EmptyRead(results) : null, notices);

            // One shape whatever the SQL was. A single statement is the overwhelming case, but a result that
            // is sometimes an object and sometimes a list is a shape a consumer has to branch on, and the
            // branch it is least likely to have written is the rare one.
            return new QueryResponse(results.Select(CellValue.SetOf).ToList());
        }
        finally
        {
            await ReleaseAsync(executor, unread, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The plan for a statement — and with <see cref="RunRequest.Analyze"/>, the measured one.
    /// <para>
    /// <b>The allow-list judges the caller's statement, and then we send our own.</b> `EXPLAIN ANALYZE`
    /// carries its own <c>BEGIN … ROLLBACK</c> (<c>ExplainSql.Measured</c>), which the allow-list would
    /// refuse if it saw it — rightly, since transaction control from outside is what defeated read-only.
    /// What is validated is what the caller asked to run; what is sent is what we wrapped it in, and the
    /// wrapper is ours rather than theirs.
    /// </para>
    /// <para>
    /// The wrapper is not optional. A plain SELECT can call a volatile function that writes, and ANALYZE
    /// genuinely runs the statement — so the rollback is what keeps "explain this" from being a write. It
    /// is not a promise that nothing happened: a sequence consumed by <c>nextval</c> does not go back, and
    /// neither does anything a trigger did outside the database.
    /// </para>
    /// </summary>
    public async Task<ICliResponse> ExplainAsync(RunRequest request, CancellationToken ct)
    {
        var (info, traits) = await PrepareAsync(request, ct).ConfigureAwait(false);

        // Before anything is sent. ExplainSql's text is Postgres' and ExplainPlanParser reads Postgres' plan
        // JSON back, so on another engine this could only ever hand the caller the server's own syntax error
        // for a command the help said it could run.
        if (!traits.Dialect.SupportsExplainPlan)
            throw new CommandFailure(
                $"'{info.Name}' does not serve query plans through bearing — its engine reports them in a "
                + "form this command cannot read. Run the query itself, or ask for the plan in Bearing.");

        var explain = request.Analyze ? ExplainSql.Measured(request.Sql) : ExplainSql.Plan(request.Sql);

        using var lease = await ConnectAsync(info, ct).ConfigureAwait(false);

        IReadOnlyList<QueryResult> results;
        var wall = Stopwatch.StartNew();
        try
        {
            // No row cap: a plan is one JSON document in one cell, and a ceiling could only truncate it.
            results = await lease.Session.Executor
                .ExecuteAsync(explain.Sql, new QueryOptions { MaxRows = null }, ct)
                .ConfigureAwait(false);
            wall.Stop();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not CommandFailure)
        {
            throw new CommandFailure($"The plan could not be read on '{info.Name}': {SafeErrorText.Of(ex)}");
        }

        // Logged as what the caller asked for, not as the wrapped batch: the record is of the statement a
        // person would recognise, and the BEGIN/ROLLBACK around it is ours.
        Log(info, request.Sql, results, wall.Elapsed);

        if (results.FirstOrDefault(r => !r.Success)?.Error is { } error)
            throw new CommandFailure($"{info.Name}: {error.Message}");

        // BEGIN and ROLLBACK produce no rows, so the one result that has any is the plan.
        var json = results.FirstOrDefault(r => r.Rows.Count > 0)?.Rows[0][0]?.ToString();
        var plan = ExplainPlanParser.Parse(json, explain.Analyzed, explain.RolledBack)
            ?? throw new CommandFailure($"{info.Name} did not return a query plan.");

        return PlanTree.Of(plan);
    }

    /// <summary>
    /// How many rows to materialise. The small default is the protection, so it applies only when nobody
    /// said otherwise; an explicit number is honoured whatever its size; and an <b>export is unlimited</b>
    /// unless the caller capped it — a capped export is a silently truncated *file*, which is what the app
    /// guards against with "a workbook missing a sheet is worse than no workbook".
    /// </summary>
    private static int? Rows(RunRequest request)
    {
        if (request.UnlimitedRows) return null;
        if (request.MaxRows is { } asked) return asked;
        return request.OutPath is null ? Commands.DefaultMaxRows : null;
    }

    /// <summary>
    /// Resolve the connection, apply the caller's timeout, and refuse anything that is not a read — what
    /// every run command shares.
    /// </summary>
    private async Task<(ConnectionInfo Info, ProviderTraits Traits)> PrepareAsync(
        RunRequest request, CancellationToken ct)
    {
        var info = WithTimeout(
            await ResolveAsync(request.Connection, ct).ConfigureAwait(false), request.TimeoutSeconds);
        var sql = request.Sql;

        // The connection's own dialect, never a default: the guard's verdict depends on whether it can read
        // this engine at all, and one it cannot read has every statement treated as risky (§1.2).
        var traits = ProviderTraits.For(info);
        var risks = WriteGuard.Describe(traits.Dialect, sql);

        // Refused here rather than at the server, for the reason §1.9 gives: the caller gets a sentence
        // naming the setting instead of a SQLSTATE. On an engine that enforces read-only in the startup
        // packet this is the early half of two; on one that does not it is the whole of it — and the exposed
        // session is built read-only either way, so this is not the only thing standing between a caller and
        // a write.
        //
        // WriteRefusal decides (§2.6 — the verdict is never re-implemented here), but the sentence is this
        // host's own. Its wording ends "Turn read-only off for this connection to write to it", which is
        // advice for the person at the keyboard and wrong for everyone reaching it through here: read-only is
        // not this connection's setting, it is forced on because the connection is exposed, and turning the
        // setting off would change nothing. Telling a caller to do something that cannot work is §1.1's
        // failure in its plainest form.
        // The verbs are taken from NamesAWrite, not from IsRisky, and the sentence is only produced when
        // there is at least one — §1.11a-bis's rule, which this call site was breaking. The guard's verdict
        // is generous by design: on T-SQL anything whose lead word is not a known read counts as risky so
        // that it gets confirmed. That is the right answer to "must this be confirmed?" and the wrong one to
        // "does this write?", so `declare @id int; select * from t` — ordinary T-SQL for a read — was being
        // refused with "so DECLARE will not run", asserting a write nobody checked (§1.1).
        //
        // Such a statement is still refused, by the allow-list below, in the words that are true of it:
        // "'DECLARE' is not a read". Falling through to it is the whole of the fix.
        //
        // The same holds for a statement the guard could not read at all (GuardIsDialectAware false — on DynamoDB,
        // PartiQL holding a form the lexer reads differently, such as `$$`): NamesAWrite is true of it so that it is
        // held, but no write was found in it, and "so SELECT — dialect not parsed will not run" framed it as one.
        // Only a verb the scan actually found (a risky verb, not the conservative default) is named here — which
        // is NamesAWrite minus the unreadable case; the unreadable statement falls through to the allow-list,
        // which refuses it as one that could not be read safely.
        var named = risks
            .Where(r => r.RiskyVerbs.Count > 0 && !r.FromConservativeDefault)
            .Select(r => r.Label)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (named.Count > 0 && WriteRefusal.Reason(info, risks) is not null)
        {
            throw Refused(
                info, sql,
                $"'{info.Name}' is exposed to external tools for reads only, so {string.Join(", ", named)} "
                + "will not run. Its owner can widen that in Bearing, or run the statement there themselves.");
        }

        // And then the allow-list, which is the guard that actually holds. WriteRefusal above is a
        // deny-list reading a server setting, and both halves of that were measured to be defeatable from
        // here: `begin read write; select nextval('s')` ran a write on a connection exposed read-only,
        // because neither BEGIN nor SET is a risky verb and the session GUC only governs the *next*
        // transaction. Nothing but an allow-list closes a hole shaped like "a statement nobody listed".
        //
        // Second rather than first only for the wording: an outright write deserves the sentence above,
        // which names the verb. Everything this catches would otherwise be reported as a server error, or
        // not caught at all.
        if (ExternalSqlPolicy.Refuse(traits.Dialect, sql) is { } notARead)
            throw Refused(info, sql, $"{info.Name}: {notARead}");

        // And last, on an engine with a full-scan question (DynamoDB): only a read Bearing can show is keyed
        // runs. Whatever the connection's "Confirm full table scans" says — that setting is a question for the
        // person at the keyboard, and nobody is at this one to answer it (Behaviour 12). Third because the two
        // checks above settle what kind of statement this is; this one only asks how much of a table a read
        // would touch.
        if (ScanGuard.TargetsFor(traits.Dialect, sql) is { Count: > 0 } targets
            && await ScanRefusalAsync(info, targets, ct).ConfigureAwait(false) is { } scan)
        {
            throw Refused(info, sql, scan);
        }

        return (info, traits);
    }

    /// <summary>
    /// The refusal for any <c>SELECT</c> in the batch that <see cref="ScanGuard"/> cannot call keyed — a full
    /// scan, or one it could not check — or null when every one is keyed.
    /// <para>
    /// <b>What is looked up, and for how long.</b> The connection is opened in its own words (a sign-in that
    /// fails says so, rather than turning into "could not check"), and the run would open it anyway. The table
    /// list and the details of each table read through an index are then given <see cref="ScanGuard.Budget"/>;
    /// whatever has not arrived by then makes the verdict <see cref="ScanVerdictKind.Undetermined"/>, which is
    /// refused here saying Bearing could not check — never that the statement scans (§1.1).
    /// </para>
    /// <para>
    /// <b>Fail closed on a statement the reduction skipped.</b> The targets come from
    /// <see cref="ScanGuard.TargetsFor"/>, which adds an unreadable one when the batch holds a read the reduction
    /// did not follow; it is refused as one Bearing could not check rather than run unclassified. The look-up is
    /// the App's too (<see cref="ScanFacts.ClassifyAsync"/>); only the sentence is this host's.
    /// </para>
    /// </summary>
    private async Task<string?> ScanRefusalAsync(
        ConnectionInfo info, IReadOnlyList<ScanTarget> targets, CancellationToken ct)
    {
        IReadOnlyList<ScanVerdict> verdicts;
        using (var lease = await ConnectAsync(info, ct).ConfigureAwait(false))
        {
            verdicts = await ScanFacts
                .ClassifyAsync(sessions, info, targets, ScanGuard.Budget, withItemCounts: false, lease.Session, ct)
                .ConfigureAwait(false);
        }

        var refusals = verdicts
            .Select(v => ScanGuard.CliRefusal(info.Name, v))
            .OfType<string>()
            .ToList();

        return refusals.Count == 0 ? null : string.Join("\n", refusals);
    }

    /// <summary>
    /// The caller's timeout, applied only if it <b>lowers</b> what the connection already allows.
    /// <para>
    /// Raising it would let a caller lift a limit the connection's owner set, which is the inversion §1.9
    /// exists to prevent: read-only and the statement timeout are the owner's settings, not the caller's.
    /// Lowering is always safe, and "do not let this exploratory query run more than five seconds" is a
    /// thing an agent should be able to say about its own query.
    /// </para>
    /// </summary>
    private static ConnectionInfo WithTimeout(ConnectionInfo exposed, int? seconds)
    {
        if (seconds is not { } asked) return exposed;

        // Zero is "no limit" in both engines, so a non-positive ask is a request to *remove* the owner's
        // timeout — the exact inversion this method exists to prevent, arriving as a number rather than as a
        // larger one. CliParser refuses anything below 1, but this method owns the rule and IBearingHost is
        // public: the guarantee has to hold where it is stated, not only where it is currently reachable.
        if (asked <= SessionPolicy.NoTimeout) return exposed;

        // The exposed record always carries a limit — ExternalAccessPolicy fills one in when the connection
        // has none — so "lower" is simply the smaller of the two.
        var current = SessionPolicy.TimeoutSeconds(exposed);
        return current > SessionPolicy.NoTimeout && asked >= current
            ? exposed
            : exposed with { StatementTimeoutSeconds = asked };
    }

    /// <summary>
    /// Write the grids to a file and report what landed, rather than returning the rows.
    /// <para>
    /// <b>An xlsx takes a sheet per result set; a CSV holds one table.</b> RFC 4180 has no way to express
    /// two tables and the app does not try either — its Export-run is xlsx-only. Refusing beats writing
    /// <c>report.1.csv</c> and <c>report.2.csv</c>: the caller named a path, and a script that then finds
    /// no file at the path it asked for is broken in a way a clear error is not.
    /// </para>
    /// <para>
    /// Only grids count. A statement that returned nothing but a message is not a sheet — an empty tab
    /// named after a <c>SET</c> would be worse than its absence — so <c>set search_path = …; select …</c>
    /// still exports as one table.
    /// </para>
    /// </summary>
    /// <param name="emptyRead">What a read that came back with no shape said for itself, on an engine whose reads
    /// can (<see cref="EmptyRead"/>) — carried into the refusal so it reads the same as the streamed path's.</param>
    /// <param name="notices">The server's notices on every page of the grids written, in result order
    /// (<see cref="FollowContinuationsAsync"/> gathers them), for <see cref="ExportResponse.Notices"/>.</param>
    private static ExportResponse Export(
        IReadOnlyList<QueryResult> results,
        string path,
        ExportFormat format,
        string connection,
        string? emptyRead,
        IReadOnlyList<string> notices)
    {
        var grids = results.Where(r => r.Columns.Count > 0).ToList();
        if (grids.Count == 0)
            throw new CommandFailure(NothingToWrite(connection, emptyRead));

        if (format == ExportFormat.Csv && grids.Count > 1)
            throw new CommandFailure(
                $"{connection}: the batch returned {grids.Count} result sets, and a CSV holds one table. "
                + "Write a .xlsx instead, or run one statement.");

        try
        {
            if (format == ExportFormat.Xlsx)
            {
                var sheets = grids
                    .Select((g, i) => new XlsxWriter.Sheet(new TableBlock(g.Columns, g.Rows), $"Result {i + 1}"))
                    .ToList();
                ResultExport.WriteWorkbook(path, sheets);
            }
            else
            {
                ResultExport.Write(path, new TableBlock(grids[0].Columns, grids[0].Rows), format, "Result 1");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CommandFailure($"Could not write {path}: {SafeErrorText.Of(ex)}");
        }

        return new ExportResponse(
            Path.GetFullPath(path), ExportFormats.Name(format), grids.Count, grids.Sum(g => (long)g.Rows.Count))
        {
            Truncated = grids.Any(g => g.Truncated),
            Notices = DistinctNotices(notices),
        };
    }

    /// <summary><paramref name="notices"/> without repeats, in the order they arrived — or null when there are
    /// none, so <see cref="ExportResponse.Notices"/> is absent rather than an empty list and an export from an engine
    /// that never sends one serialises exactly as before.</summary>
    private static IReadOnlyList<string>? DistinctNotices(IEnumerable<string> notices)
    {
        var distinct = notices.Distinct(StringComparer.Ordinal).ToList();

        return distinct.Count == 0 ? null : distinct;
    }

    /// <summary>Adds <paramref name="page"/>'s server notice (<see cref="CellValue.NoticeOf"/>), when it has one.</summary>
    private static void Note(ICollection<string> notices, QueryResult page)
    {
        if (CellValue.NoticeOf(page) is { } notice) notices.Add(notice);
    }

    /// <summary>
    /// The streamed half of <see cref="Export"/>: one row-returning statement, written to a CSV batch by
    /// batch. The file is the same bytes the materialising path would have produced — both render through
    /// <c>TableFormats.WriteCsvHeader</c>/<c>WriteCsvRow</c> — and the temp-file-and-move means a read that
    /// fails part-way (a timeout, a dropped connection, a server error at row 900,000) leaves no file rather
    /// than a plausible-looking fraction of one.
    /// <para>
    /// The log entry is written here rather than through <see cref="Log"/>, because there is no
    /// <c>QueryResult</c> to take a row count and an error from — the count is what reached the file.
    /// </para>
    /// </summary>
    private async Task<ICliResponse> StreamCsvAsync(
        ConnectionInfo info,
        string sql,
        string path,
        IAsyncEnumerable<RowBatch> batches,
        FirstPage first,
        CancellationToken ct)
    {
        var wall = Stopwatch.StartNew();
        ResultExport.StreamedCsv written;
        try
        {
            written = await ResultExport.WriteCsvStreamAsync(path, batches, ct).ConfigureAwait(false);
            wall.Stop();
        }
        // The file, not the statement. Reported as what it is and **not logged as a failed execution**: the
        // statement ran, and an audit row saying it failed with "Could not find a part of the path" is a
        // false record of what happened on the server (§1.11d).
        catch (ResultExport.ExportWriteException ex)
        {
            throw new CommandFailure(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not CommandFailure)
        {
            // A streamed read reports failure by throwing, so unlike the materialising path there is no
            // unsuccessful QueryResult to log. Recording it by hand keeps a failed export in the history
            // beside a failed query, which is the whole point of logging this path at all (§1.11d).
            wall.Stop();
            var reason = SafeErrorText.Of(ex);
            Write(info, sql, wall.Elapsed, rows: 0, success: false, error: reason);
            throw new CommandFailure($"The query could not be run on '{info.Name}': {reason}");
        }

        // No shape at all — not merely no rows. Nothing was written (WriteCsvStreamAsync moves nothing into
        // place without a header), so this refuses exactly as the materialising path does and leaves any
        // file already at that path alone.
        //
        // Judged *before* the row is logged: the command exits 1 having written no file, and recording that
        // as a successful execution would put a line in the user's history that the command's own exit code
        // contradicts.
        if (written.Columns == 0)
        {
            var refusal = NothingToWrite(info.Name, first.EmptyRead);
            Write(info, sql, wall.Elapsed, rows: 0, success: false, error: refusal);
            throw new CommandFailure(refusal);
        }

        Write(info, sql, wall.Elapsed, written.Rows, success: true, error: null);

        return new ExportResponse(
            Path.GetFullPath(path), ExportFormats.Name(ExportFormat.Csv), Results: 1, written.Rows)
        {
            Truncated = written.Truncated,
            Notices = DistinctNotices(first.Notices),
        };
    }

    // ---- reads continued by token ---------------------------------------------------------------

    /// <summary>How many rows each continuation call asks for while an export follows a read to its end. The
    /// engine still ends a call early at its own page rules (DynamoDB: 10 requests), so this bounds memory per
    /// call, not the read.</summary>
    internal const int ContinuationChunkRows = 1000;

    /// <summary>
    /// Whether this engine's reads continue from a server-side token (<see cref="QueryResult.Continuation"/>)
    /// rather than by re-running with an offset. Asked only where it must be known before anything runs — the
    /// streamed CSV picks its source up front. The engine's own declared fact
    /// (<see cref="ProviderTraits.ReadsContinueByToken"/>), not inferred from another one.
    /// </summary>
    private static bool ContinuesByToken(ProviderTraits traits) => traits.ReadsContinueByToken;

    /// <summary>
    /// <paramref name="results"/> held to <paramref name="maxRows"/>: a result with more rows keeps the first
    /// <paramref name="maxRows"/> and says it was truncated. Only an engine whose page can overshoot its cap
    /// (DynamoDB on a filtered read, see <see cref="IQueryExecutor.ExecuteContinuationAsync"/>) ever has more; for
    /// the rest this changes nothing. Its continuation is dropped with the rows: what follows the token is no longer
    /// what follows the rows kept. Pure: the token it drops is the caller's to release (<see cref="QueryAsync"/> does).
    /// </summary>
    internal static IReadOnlyList<QueryResult> Capped(IReadOnlyList<QueryResult> results, int? maxRows)
        => maxRows is not { } cap || results.All(r => r.Rows.Count <= cap)
            ? results
            : results.Select(r => Capped(r, cap)).ToList();

    private static QueryResult Capped(QueryResult result, int cap)
        => result.Rows.Count <= cap
            ? result
            : result with
            {
                Rows = result.Rows.Take(Math.Max(0, cap)).ToList(),
                RowCount = Math.Max(0, cap),
                Truncated = true,
                Continuation = null,
            };

    /// <summary>The continuation of each of <paramref name="results"/> that has one, in order.</summary>
    private static List<string> Held(IEnumerable<QueryResult> results)
        => results.Select(r => r.Continuation).OfType<string>().ToList();

    /// <summary>
    /// Releases continuations the command will not read on (<see cref="IQueryExecutor.ReleaseContinuationAsync"/>),
    /// so the server can free what each holds before the process exits.
    /// <para>
    /// <b>Awaited</b>, because a process that exits abandons a request still in flight, and <b>started together</b>,
    /// so a batch of statements waits for one bound rather than one each. <b>Never the command's problem</b>: the
    /// executor promises not to throw, and this does not rely on it — a release that throws, faults or is cancelled
    /// is dropped. A cancelled command (Ctrl+C) releases nothing. Nothing is logged or said about it, and no token
    /// is put into any text (§1.3).
    /// </para>
    /// </summary>
    private static Task ReleaseAsync(IQueryExecutor executor, IReadOnlyCollection<string> tokens, CancellationToken ct)
        => tokens.Count == 0 || ct.IsCancellationRequested
            ? Task.CompletedTask
            : Task.WhenAll(tokens.Select(token => ReleaseOneAsync(executor, token, ct)));

    private static async Task ReleaseOneAsync(IQueryExecutor executor, string token, CancellationToken ct)
    {
        try { await executor.ReleaseContinuationAsync(token, ct).ConfigureAwait(false); }
        catch { /* best-effort: a cursor that was not closed expires on the server, as it would have without this */ }
    }

    private static int ChunkFor(int? maxRows, long taken)
        => maxRows is { } cap
            ? (int)Math.Max(1, Math.Min(ContinuationChunkRows, cap - taken))
            : ContinuationChunkRows;

    /// <summary>
    /// Each result that carries a <see cref="QueryResult.Continuation"/>, followed with
    /// <see cref="IQueryExecutor.ExecuteContinuationAsync"/> until the engine says it is exhausted or
    /// <paramref name="maxRows"/> rows are held — so an export holds the whole answer, not its first page. A
    /// result with no continuation (every other engine's) is returned as it was.
    /// <para>
    /// A continuation call that fails ends the batch with that failure in place, so the caller logs it and writes
    /// nothing: a file holding the pages before the error would be a plausible-looking fraction of the answer.
    /// </para>
    /// <para>
    /// <paramref name="notices"/> receives the server's notice of every page of every grid (a result with columns,
    /// the only kind an export writes), in result order and page order — a later page's included, which the merged
    /// result cannot carry: its <see cref="QueryResult.Notice"/> stays the first page's.
    /// </para>
    /// <para>
    /// <paramref name="unread"/> receives every token it will not read on — the one <paramref name="maxRows"/>
    /// stopped at, or what it held and had not followed when a page failed or threw — on every exit. It releases
    /// none itself: the caller does, once its clock has stopped (<see cref="QueryAsync"/>, <see cref="ReleaseAsync"/>).
    /// </para>
    /// </summary>
    private static async Task<IReadOnlyList<QueryResult>> FollowContinuationsAsync(
        IQueryExecutor executor,
        IReadOnlyList<QueryResult> results,
        int? maxRows,
        ICollection<string> notices,
        ICollection<string> unread,
        CancellationToken ct)
    {
        var followed = new List<QueryResult>(results.Count);

        // What this method holds and will not read on goes to `unread`: the token a read stopped at (the cap),
        // and — when the read ends early, by a failed page or an exception — the token in hand and the tokens of
        // the results it never got to.
        var notFollowed = new Queue<string>(Held(results));
        string? next = null;
        try
        {
            foreach (var result in results)
            {
                if (result.Columns.Count > 0) Note(notices, result);

                if (result.Continuation is not { } token)
                {
                    followed.Add(result);
                    continue;
                }

                notFollowed.Dequeue();
                if (!result.Success)
                {
                    unread.Add(token);
                    followed.Add(result);
                    continue;
                }

                var rows = new List<object?[]>(result.Rows);
                var duration = result.Duration;
                next = token;
                while (next is not null && (maxRows is not { } cap || rows.Count < cap))
                {
                    var page = await executor
                        .ExecuteContinuationAsync(next, ChunkFor(maxRows, rows.Count), ct)
                        .ConfigureAwait(false);
                    if (!page.Success)
                    {
                        followed.Add(page);

                        return followed;
                    }

                    Note(notices, page);
                    rows.AddRange(page.Rows);
                    duration += page.Duration;
                    next = page.Continuation;
                }

                // A page can overshoot the cap (a filtered DynamoDB read); the cap is the caller's, so it is held here.
                var trimmed = maxRows is { } held && rows.Count > held;
                if (trimmed) rows.RemoveRange(maxRows!.Value, rows.Count - maxRows.Value);

                // The first page's message described that page (the engine's request-budget notice), and is no longer
                // true of the whole. Truncated is the cap stopping the read — a token still in hand, or rows dropped.
                followed.Add(result with
                {
                    Rows = rows,
                    RowCount = rows.Count,
                    Duration = duration,
                    Message = null,
                    Truncated = next is not null || trimmed,
                    Continuation = null,
                });

                if (next is not null) unread.Add(next);
                next = null;
            }

            return followed;
        }
        finally
        {
            // `next` is still set when a page failed or threw: that token was sent and answered with no page.
            if (next is not null) unread.Add(next);
            foreach (var token in notFollowed) unread.Add(token);
        }
    }

    /// <summary>
    /// The streamed form of <see cref="FollowContinuationsAsync"/> for one statement: the first page from
    /// <see cref="IQueryExecutor.ExecuteAsync"/>, then each continuation as it lands, one page in memory at a
    /// time. Honours <see cref="RowBatch"/>'s contract (§5.7): every batch carries the first page's columns, a
    /// read always ends with a tail batch, and only the tail says <c>Truncated</c> — when
    /// <paramref name="maxRows"/> stopped the read with a token still in hand. A failure is thrown, as a stream
    /// reports one.
    /// <para>
    /// <b>The statement here is a read</b> — the allow-list admitted nothing else (§1.11a) — so its result is a
    /// row result even when it names no column: a DynamoDB <c>SELECT</c> that found no item, on a table whose key
    /// attributes could not be read, has none to name. It still yields its (empty) tail rather than nothing, which
    /// is the shape of a statement that returns no rows at all; what the read said for itself goes to
    /// <paramref name="first"/> so the refusal can say it.
    /// </para>
    /// <para>
    /// The token it holds when it stops short — the cap, a failed page, an exception, a consumer that stops reading —
    /// is handed out in a <c>finally</c> to <see cref="FirstPage.Unread"/>, and released by the caller once the
    /// file is in place and the log entry written (<see cref="QueryAsync"/>); a stream read to its end holds none.
    /// </para>
    /// </summary>
    private static async IAsyncEnumerable<RowBatch> ContinuedRowsAsync(
        IQueryExecutor executor,
        string sql,
        int? maxRows,
        FirstPage first,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var results = await executor
            .ExecuteAsync(sql, new QueryOptions { MaxRows = maxRows }, ct)
            .ConfigureAwait(false);

        var page = results.FirstOrDefault(r => !r.Success)
                   ?? results.FirstOrDefault(r => r.Columns.Count > 0)
                   ?? results.FirstOrDefault();
        if (page is null) yield break;

        first.EmptyRead = EmptyRead([page]);

        var columns = page.Columns;
        long taken = 0;

        // The token this stream holds and has not read to the end — the page just read's, set once that page is
        // known to be good. However the stream stops (the cap, a failed page, an exception, the consumer ending
        // its enumeration) the finally hands it out for the caller to release; a stream read to the end holds none.
        // When a page fails it is still the token that page was asked for with.
        string? inHand = null;
        try
        {
            while (true)
            {
                if (page.Error is { } error) throw new InvalidOperationException(error.Message);

                inHand = page.Continuation;
                Note(first.Notices, page);

                // A page can overshoot the cap (a filtered DynamoDB read): the rows past it are dropped and the tail
                // says the read was cut, as when the cap stops it with a token in hand.
                var rows = page.Rows;
                var over = maxRows is { } held && taken + rows.Count > held;
                if (over) rows = rows.Take((int)(maxRows!.Value - taken)).ToList();

                taken += rows.Count;
                var next = !over && page.Continuation is { } token && (maxRows is not { } cap || taken < cap) ? token : null;
                if (next is null)
                {
                    yield return new RowBatch(columns, rows, Truncated: page.Continuation is not null || over);
                    yield break;
                }

                yield return new RowBatch(columns, rows, Truncated: false);

                page = await executor.ExecuteContinuationAsync(next, ChunkFor(maxRows, taken), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (inHand is not null) first.Unread.Add(inHand);
        }
    }

    /// <summary>What <see cref="ContinuedRowsAsync"/> learned about the read that the row stream cannot carry. Written
    /// as pages arrive (the first before the first batch is yielded), read after the stream ends.</summary>
    private sealed class FirstPage
    {
        public string? EmptyRead { get; set; }

        /// <summary>The token the stream held when it stopped short, if any — the caller's to release, after its
        /// clock has stopped (<see cref="QueryAsync"/>). Empty for a stream read to its end.</summary>
        public List<string> Unread { get; } = [];

        /// <summary>The server's notice of each page read, in page order (repeats kept; the response drops them).
        /// Empty on a stream that is not read by continuation — <see cref="IQueryExecutor.StreamRowsAsync"/>'s
        /// batches carry none, and no engine streamed that way sets a notice.</summary>
        public List<string> Notices { get; } = [];
    }

    /// <summary>The sentence a successful read with no shape gave for itself (DynamoDB: "The SELECT returned no
    /// items."), or null.</summary>
    private static string? EmptyRead(IEnumerable<QueryResult> results)
        => results.FirstOrDefault(r => r.Success && r.Columns.Count == 0)?.Message is { Length: > 0 } said
            ? said.Trim()
            : null;

    /// <summary>The one refusal for an export with nothing to write, the same from the streamed and the
    /// materialised path: the generic sentence, then what the read said for itself when it said something.</summary>
    private static string NothingToWrite(string connection, string? emptyRead)
        => emptyRead is null
            ? $"{connection}: that statement returned no rows to write."
            : $"{connection}: that statement returned no rows to write. {emptyRead}";

    // ---- the record -----------------------------------------------------------------------------

    /// <summary>
    /// A refusal, recorded and then thrown. **Refusals are logged, not only executions** — §1.3 calls the
    /// log "the record of SQL the user ran", and a statement refused before it reached the server did not
    /// run. But the reason this path exists at all is that the caller is not the person at the keyboard,
    /// and "an agent tried to drop a table and was stopped" is the single most useful line the log can
    /// hold. It is written with <c>Success = false</c> and the refusal as the error, which is the shape a
    /// failed execution already has.
    /// </summary>
    private CommandFailure Refused(ConnectionInfo info, string sql, string reason)
    {
        Write(info, sql, TimeSpan.Zero, rows: 0, success: false, error: reason);
        return new CommandFailure(reason);
    }

    private void Log(ConnectionInfo info, string sql, IReadOnlyList<QueryResult> results, TimeSpan elapsed)
        => Write(
            info, sql, elapsed,
            results.Sum(r => r.RowCount),
            results.All(r => r.Success),
            results.FirstOrDefault(r => !r.Success)?.Error?.Message);

    private void Write(
        ConnectionInfo info, string sql, TimeSpan duration, long rows, bool success, string? error)
    {
        // Best-effort, like every other use of the log (§5.2): a history that cannot be written must not
        // cost the caller their result. The app's own path swallows here too.
        try
        {
            log?.Append(new QueryLogEntry
            {
                ExecutedAt = DateTimeOffset.UtcNow,
                ProviderId = info.ProviderId,
                ConnectionName = info.Name,
                ConnectionId = info.Id,
                Environment = string.IsNullOrWhiteSpace(info.Environment) ? null : info.Environment,
                Database = info.Database,
                SqlText = sql,
                Duration = duration,
                RowCount = rows,
                Success = success,
                ErrorMessage = error,
                // What makes the row tellable from one the user ran themselves.
                Origin = QueryOrigin.Cli,
            });
        }
        catch { /* the record is not worth the answer */ }
    }

    // ---- resolution ---------------------------------------------------------------------------

    private async Task<Project> OpenProjectAsync(CancellationToken ct)
    {
        try
        {
            return await projects.OpenAsync(projectDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CommandFailure($"The Bearing project could not be read: {SafeErrorText.Of(ex)}");
        }
    }

    /// <summary>
    /// The connection a call named, as an external host must open it — or a sentence saying why it cannot.
    /// <para>
    /// A name that matches a connection the user has <i>not</i> exposed is told so plainly rather than
    /// reported as missing. Hiding it would be theatre: a caller that can run this process can read the same
    /// <c>project.json</c> it reads. What the message buys is a caller that can say "ask the owner to expose
    /// staging" instead of insisting the connection does not exist.
    /// </para>
    /// </summary>
    private async Task<ConnectionInfo> ResolveAsync(string name, CancellationToken ct)
    {
        var project = await OpenProjectAsync(ct).ConfigureAwait(false);

        var matches = project.Manifest.Connections
            .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
            throw new CommandFailure(
                $"There is no connection called '{name}'. "
                + $"Run `bearing {Commands.Connections}` for the ones there are.");

        // Two connections may share a name — nothing stops it, and the panel tells them apart by folder.
        // Picking one would be picking a server, so it says so instead.
        if (matches.Count > 1)
            throw new CommandFailure($"'{name}' matches more than one connection in this project, so it is ambiguous.");

        var saved = matches[0];
        if (ExternalAccessPolicy.ForExternalHost(saved) is not { } exposed)
            throw new CommandFailure(
                $"'{saved.Name}' is not exposed to external tools. Its owner can allow it in Bearing's "
                + "connection settings.");

        if (ExternalAccessPolicy.UnavailableReason(exposed) is { } unavailable)
            throw new CommandFailure(unavailable);

        return exposed;
    }

    private async Task<SessionLease> ConnectAsync(ConnectionInfo info, CancellationToken ct)
    {
        try
        {
            return await sessions.AcquireAsync(info, ct).ConfigureAwait(false);
        }
        catch (ConnectionFailedException ex)
        {
            // Already a sentence written for a person — the resolver and the factory both phrase these.
            throw new CommandFailure(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CommandFailure($"Could not connect to '{info.Name}': {SafeErrorText.Of(ex)}");
        }
    }

    private async Task<ISchemaSnapshot> SnapshotAsync(
        ConnectionInfo info, ConnectionSession session, CancellationToken ct)
    {
        ISchemaSnapshot? snapshot;
        try
        {
            snapshot = await sessions.EnsureSchemaAsync(session, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CommandFailure($"The catalog of '{info.Name}' could not be read: {SafeErrorText.Of(ex)}");
        }

        return snapshot ?? throw new CommandFailure($"The catalog of '{info.Name}' could not be read.");
    }

    private string EngineName(ConnectionInfo info)
    {
        try { return providers.Get(info.ProviderId).DisplayName; }
        // A project naming an engine this build does not have. The id is still the truest thing we can say
        // about it, and it is not a reason to fail the whole listing.
        catch (Exception) { return info.ProviderId; }
    }

    /// <summary>Split <c>schema.table</c>, leaving a bare name unqualified so the snapshot resolves it
    /// through the search path the way the editor would.</summary>
    internal static (string? Schema, string Name) SplitQualified(string table)
    {
        var trimmed = table.Trim().Trim('"');
        var dot = trimmed.LastIndexOf('.');
        return dot <= 0 || dot == trimmed.Length - 1
            ? (null, trimmed)
            : (trimmed[..dot].Trim('"'), trimmed[(dot + 1)..].Trim('"'));
    }

    /// <summary>The name as one unqualified name, dots and all — the outer quotes and whitespace
    /// <see cref="SplitQualified"/> trims, and nothing else.</summary>
    internal static string Unsplit(string table) => table.Trim().Trim('"');
}
