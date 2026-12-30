---
paths:
  - "src/Bearing.Sql/{AliasResolver,CompletionEngine,FromClauseExtractor,GoToDefinition,ISqlDialect,ISqlParseRules,ParseDepth,PgCompletionRules,StatementStartHint}.cs"
  - "src/Bearing.Sql/*{Dialect,ParseRules}.cs"
  - "src/Bearing.App/Completion/**"
  - "tests/**/*Completion*.cs"
  - "tests/**/{AliasResolver,GoToDefinition,ParseRulesSeam,TSqlDepthGuard}*.cs"
---

# Completion and Go to Definition (§9.5, §9.11)

**SQL intelligence:** ANTLR4 grammars — PostgreSQL, T-SQL **and** MySQL — behind one antlr4-c3 completion engine, each dialect handing over its own rule set (`Bearing.Sql`, `ISqlDialect.ParseRules`, §9.5). DynamoDB's PartiQL (`PartiQlDialect`) has no grammar: it is read with the PostgreSQL lexer (splitting, write guard, scan targets) and completes through the PostgreSQL rule set, so keyword completion is Postgres' (table names and declared key attributes still complete). Elasticsearch and OpenSearch have no grammar either: the hand-written `SearchScan` reads their four languages (Elasticsearch SQL, ES|QL, OpenSearch SQL, PPL — splitting, language per statement, write guard, redaction); a SQL statement completes index and field names through a borrowed rule set (PostgreSQL's on Elasticsearch, MySQL's on OpenSearch), and nothing completes inside ES|QL or PPL (`ISqlDialect.CompletesAt`)

## §9.5 — antlr4-c3 completion
One `CodeCompletionCore`, per-dialect `ISqlParseRules` (`PgParseRules` / `TSqlParseRules` /
`MySqlParseRules`).
- Preferred rules: prefer the rule that **contains** the name (`expression`), keep inner rules where no
  container reaches (`full_column_name` for `update … set`). A rule only reachable under another preferred
  rule is dead.
- Treat "adding rule X silenced rule Y" as unverified until probed.
- WHEN touching a rule set, probe real carets and keep the probe as a test. Popup **size** is asserted
  (`A_predicate_popup_is_short_and_column_led`), not just intent.

## §9.11 — Go to definition (#117)
- `GoToDefinition.Resolve(sql, caret, snapshot)` is pure; caret position in a dotted chain decides the
  answer; aliases via `FromClauseExtractor`; returns null rather than guessing.
- `ConnectionsViewModel.RevealRelationAsync` descends (matching via `SchemaTreeReveal`) and returns
  `SchemaRevealResult`. Match schema + name, never `Title`.
