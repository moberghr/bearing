---
paths:
  - "src/Bearing.Core/Schema/**"
  - "src/Bearing.Data/**/*{CatalogValues,MetadataReader}.cs"
  - "src/Bearing.Sessions/SchemaBrowser.cs"
  - "src/Bearing.App/ViewModels/{ConnectionsViewModel,RelationDetailText,Schema*}.cs"
  - "src/Bearing.App/Workspace/{PartitionMap,SchemaTree*}.cs"
  - "src/Bearing.App/Controls/{SidebarView*,TreeChrome.cs}"
  - "tests/**/*{Breadth,Metadata,ObjectKind}*.cs"
  - "tests/**/{ObjectSize,PartitionMap,PostgresRole,PostgresTableDetail,RelationDetail,RoleNode,Schema,SelectTopRowsNode,TreeChrome,TreeScroll}*.cs"
---

# Schema Tree and Catalog Reads (§1.7, §5.6, §9.8, §9.9, §9.10b, §9.14)

Which catalog columns must never be selected is §1.8, in `security.md`.

## §1.7 — Roles (#120)
- Read `pg_roles`, never `pg_authid`; `RoleInfo` has no hash field.
- Grants are read-only — never generate `GRANT`/`REVOKE`. Render privileges as words, not `arwd`.
- `RoleGrants.Visible` distinguishes "refused" from "none". `ConnectionLimit == -1` is *unlimited*,
  `ValidUntil == null` is *no expiry*.

## §5.6 — Size reads tolerate vanished relations
A null from `pg_total_relation_size` and similar is skipped, not reported as 0. WHEN calling size/location
functions, decide what absence means before `GetInt64` does.

## §9.8 — Late tree reads that add rows start in `OnChildrenAttached`
`EnsureChildrenAsync` clears `Children` after `LoadChildrenAsync`, so appends belong in
`OnChildrenAttached`. Relabel-only reads (`FillSizesAsync`) are fine elsewhere. Raise an internal event
(`SizesLoaded`, `ObjectKindsLoaded`, `RolesLoaded`) so tests can wait.

## §9.9 — Explorer object kinds (#119 / #120)
- `GetDatabaseObjectsAsync` returns `DatabaseObjectKinds` in one late call (§9.8); each kind is
  best-effort on its own (`Best`) — so a broken query looks empty; only a live test catches it.
- Policies shown per table and per database. Procedures are their own group. Roles hang off the server.
- Postgres facts: exclude `relkind = 'c'` composite types; sequence ownership uses `deptype in ('a','i')`;
  pagila's sequences have no `OWNED BY`; a sequence's type is its own; null `last_value` ≠ 0.
- Don't write `$1 is null or …` with an untyped null — append the predicate instead.

## §9.9a — Explorer placement
- Defaults, identity, generated, collation, comments → `TableDetails`, not `ColumnInfo` (snapshot is the
  completion hot path). Generated never also reports a default; identity outranks default; only
  non-default collations shown. Comments go through `RelationDetailText.WithComment`.
- Partitions are children (`TableInfo.PartitionOf`, in the snapshot); orphaned partitions stay top-level.
- Rules exclude `_RETURN`. Tablespaces on the server node; event triggers, publications, foreign servers
  per database.
- Long-tail kinds share `SchemaObjectInfo` + `SchemaObjectNodeViewModel`; graduate to a record only when a
  field is used. `DatabaseObjectKinds` uses init-properties with empty defaults.

## §9.9b — Tree pitfalls
1. Late appends need a generation guard (`LoadGeneration` / `IsCurrentLoad`).
2. Pass hierarchies whole (`PartitionMap`, indexed), not sliced.
3. `left join` on one-to-many catalogs (`pg_inherits`) fans out — use a scalar subquery.
4. Model subscriptions must be detached when the visual is rebuilt (`_layoutSubscriptions`).
5. Write-time invariants need enforcing on existing state too (`DropHiddenColumns`).
6. Name coordinate spaces (visible-column count vs `DisplayIndex`; `ResultColumnMenu.FreezeThrough`).

## §9.10b — Selecting a tree row must not scroll sideways
`TreeChrome` rewrites `TreeViewItem` bring-into-view to a zero-width rect at an x inside the viewport
(vertical reveal kept for F12). Class handler must run after Avalonia's (`RunClassConstructor` in the
static init); scoped to trees `Apply` was called on and to requests targeting the row container itself.
Tests must start from a non-zero horizontal offset.

## §9.14 — Database node shapes (#132)
`AppSettings.SchemaTreeMode`: **Simple** (default — relations inline, long tail in `Other objects`) or
**Full** (schema-first, database-wide kinds in `Administer`).
- `Arrange()` is the only builder, from cached data; a toggle re-reads nothing. Mode read live
  (`Func<SchemaTreeMode>`). Expansion below the database row isn't preserved.
- Kinds landing: Simple appends the bucket; Full re-arranges. Full collapses the schema level for a
  single-schema database. Decisions live in pure `SchemaTreeShape`.

### §9.14a — Deep relations
`DatabaseNodeViewModel.Relations` and `SchemaTreeReveal.RelationsUnder` recurse over materialised nodes
only. Sizes are cached (`_sizes`) and applied as rows are built (`ApplyCachedSizes`). Reveal expands only
the named schema.

### §9.14b — Counts
Landed-and-empty shows `—`; not-landed isn't built. Empty buckets are omitted. `Other objects` counts
objects, not sub-groups.
