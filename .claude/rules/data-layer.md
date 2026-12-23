---
paths:
  - "src/Bearing.{Data,Persistence,Results}/**"
  - "src/Bearing.Core/Data/{BatchEvent,QueryResult}.cs"
  - "src/Bearing.App/Results/{BatchRunAssembler,ContinuationPaging,ResultSetBuilder,RowCollection}.cs"
  - "src/Bearing.App/ViewModels/{ExecutionViewModel,ResultSetViewModel}.cs"
  - "tests/Bearing.{Data,Persistence}.Tests/**"
  - "tests/**/{Batch,FetchAll,StreamedCsv}*.cs"
---

# Data Layer Rules (§5.x)

Raw ADO.NET — **no ORM**. The six engines are query targets; SQLite is local app state.

One engine's rules are in its own file: `postgres.md` (§5.1, §5.5), `mysql.md` (§5.1a), `dynamodb.md` (§5.1b),
`search-engines.md` (§5.1c). Pools (§5.3) are in `connections.md`, writes (§5.4) in `writes.md`,
catalog size reads (§5.6) in `schema-tree.md`.

## §5.2 — SQLite (`Bearing.Persistence`)
Best-effort: persistence failures must never crash the app — surface in the status bar, swallow on
shutdown/save. Pruning uses `julianday()` + FTS `'rebuild'`.

## §5.7 — Streamed batches
- Every `RowBatch` carries `Columns` (positional). A row-returning stream always yields a tail batch, even
  when empty; a no-result statement yields nothing.
- `TableFormats.WriteCsvHeader` / `WriteCsvRow` are the one CSV rendering (byte-identical streamed vs
  batch, `StreamedCsvExportTests`). Fakes fill-and-yield like the real executors.
- xlsx has no streaming form.

## §5.8 — A batch is read to the end; only a lone statement pages
- `ResultSetBuilder.IsBatch(dialect, sql)` (the connection's own split, `@set` lines blanked) is the one
  definition, shared by the run and the result sets.
- A lone statement reads one page (server-side limit) and pages/counts/fetches against its own text.
- A batch runs once with `MaxRows = ResultFetchAllMaxRows` per set and is **never** pageable: its text is not one
  query (`declare @x …; select …` can't sit in a derived table), and re-reading set *N* would re-run the rest.
- `HasMore = Truncated` always — a cut set never looks complete. `IsCutShort` (more rows, can't page) shows
  "first N rows", names the limit in the status, and refuses export (single and workbook).
- A batch **streams** (`IQueryExecutor.ExecuteStreamingAsync` → `BatchEvent`s: `ResultStarted` / `ResultRows` /
  `ResultEnded` / `BatchCompleted`). The real executors observe the very loop `ExecuteAsync` runs (`BatchStream`,
  a bounded channel — don't write a second read loop); the interface default replays `ExecuteAsync` for fakes/demo.
- `BatchRunAssembler` publishes each set when it begins (`SetRunResults`, then `ExtendRunResults` — one run, one
  stamp) and settles `StatementIndex`/`ExecutedSql`/messages at completion. An error part-way keeps earlier sets
  (streaming only; `ExecuteAsync` still reports the failure alone). Esc/error mark the set being read cut short.
- A cancelled streamed batch is still logged (unsuccessful): what it ran before Esc reached the server (§1.6).
- **Except an engine whose reads continue by token** (`ProviderTraits.ReadsContinueByToken` — DynamoDB,
  Elasticsearch, OpenSearch): its batch takes the lone-statement path (first page per set, `MaxRows =
  ResultPageSize`), and each set pages from its own `Continuation` (`BuildOne`: `pageable || Continuation is not
  null`). Read to the ceiling, an unfiltered scan in a batch would run far past the one page §1.9c lets it run
  unasked, and a set the request budget cut would lose its token; a search engine's SQL set keeps its cursor the
  same way (§5.1c). `HasMore = Continuation is not null || Truncated`.
