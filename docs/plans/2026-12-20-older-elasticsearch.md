# Plan — Elasticsearch 6.8 – 7.x, and a 401 without a challenge (#209)

Spec: `docs/specs/2026-12-20-older-elasticsearch.md`. Five batches, each green (`dotnet build`, `dotnet test
tests/Bearing.Data.Tests --filter Search`) before the next.

## B1 — SearchServer + factory
- Create `SearchServer` (record, `Parse`, `Unknown`, decisions D1) and `SearchServerTests` first (red).
- `SearchResponse.Challenged` (init, default false); `HttpSearchApi` sets it from `WWW-Authenticate`.
- `SearchErrors`: `TooOldSentence`, `SqlUnavailableSentence`, `EsqlUnavailableSentence`, `NoChallengeSentence`;
  envelope reads top-level `Message`/`message`; `SearchServerTooOldException`.
- Factory: `ServerAsync` (cache an answer only); `TestConnectionAsync` primes it and refuses below the floor;
  `Judge` splits 401 by `Challenged`.
- Update the 401 fakes that mean a sign-in (add `Challenged = true` / the header in `Canned`); new tests for the
  challenge-less 401, the floor and the cache.
- Boundary: no reader/executor change yet.

## B2 — Catalog
- Reader asks `ServerAsync` (floor refused), builds the cat and mapping paths from it; `ParseIndices` drops closed.
- `SearchMappings.Fields` throws on a typed shape.
- Tests: paths per version (fake records the path), closed rows, typed shape error, typeless 6.x answer read.

## B3 — Endpoints and refusals
- `SearchEndpoint.ClosePath`; `EndpointFor(engine, language, server)`; remove `SearchContinuation.Endpoint`.
- Executor: server per call; floor + language refusals before sending; continuation and close to the issuing path.
- Tests: 6.x path, continuation and close path on 6.x, OSS SQL refused, ES|QL 8.10 refused / 8.11 sent, floor.

## B4 — Live
- Container on 19203; `SearchTestServer.LegacyEndpoint`/`LegacyInfo`; `SearchLegacyLiveTests`; closed index in
  `SearchLiveTests`; run the live suite with all four containers (0 skipped).

## B5 — Words
- §5.1c, §1.9d, §4.2, README "Tested against", CI comment.
