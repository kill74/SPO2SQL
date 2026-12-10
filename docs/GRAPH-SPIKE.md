# Microsoft Graph spike

**Status: prototype, not wired into the sync pipeline.** The reader and
converter live in `src/SPO2SQL.Core/SharePoint/Graph/` and are covered by
unit tests with a fake HTTP handler (`GraphListReaderTests`). Nothing in the
production path calls them. This document records what was learned, the
open decisions, and how to benchmark against a live tenant before any
production integration.

## Why Graph?

CSOM is the current read path: verbose XML payloads, one `ExecuteQueryAsync`
round trip per 500-item page, and incremental sync by `Modified >= watermark`
CAML (which re-reads boundary items and cannot detect deletions). Graph
offers JSON, `$select`/`$expand` projection, `@odata.nextLink` paging, and —
most importantly — **delta queries**: `/items/delta` returns only changes
(including deletions, which CSOM incremental cannot see) plus a
`@microsoft.graph.deltaLink` token for the next incremental round.

## What the spike does

- `GraphListReader` resolves site → list by display name, then streams pages
  as `ISyncItem`s with the same shape `SPOList.ReadPagesAsync` produces, so
  the existing staging/bulk-copy/apply machinery can consume either source.
- Delta mode: first pass uses `/items/delta` and captures `DeltaLink`;
  a reader constructed with `initialDeltaLink` starts from that URL verbatim
  and returns only changes. 429/503/408/504 responses retry honouring
  `Retry-After` (capped at 5 minutes).
- `GraphSyncItem`/`GraphFieldConverter` map Graph `fields` JSON onto the CLR
  shapes `SQLInteraction.ConvertFieldValue` already handles:
  lookup objects → `FieldLookupValue` (id only — see finding 2),
  URL objects → `FieldUrlValue`, multi-value arrays → `; `-joined text or
  `FieldLookupValue[]`, calculated `{value}` unwrapped, numbers/bools/strings
  passed through, JSON null → `DBNull.Value`.
- Auth: `SPOUser.GetAccessTokenAsync(siteUrl, scope)` overload caches tokens
  per OAuth scope; Graph needs `https://graph.microsoft.com/.default`
  (app-only certificate auth works unchanged).

## Findings / open decisions

1. **Integer item ID**: Graph's item `id` is a string GUID, but the SQL
   layer's `SourceItemId` is SharePoint's integer ID. Graph carries it in
   `fields` as `Id`/`ID`; the converter requires it and fails loudly when
   absent. Verify on the live tenant that every synced list exposes it
   (it is not projected unless requested in `fields`).
2. **CSOM value types are hard to fabricate**: `FieldLookupValue.LookupValue`
   is read-only with no constructor to set it. The pipeline only consumes
   `LookupId`, so the converter populates that alone — but a production
   design should consider returning plain dictionaries/tuples from the
   reader instead of mimicking CSOM types.
3. **Person/User fields are the big schema decision**: CSOM `User` fields
   become integer `LookupId` in `[int]` columns. Graph identifies users by
   GUID/UPN/email/displayName. The spike surfaces email text, which does
   **not** fit `[int]` columns. Production options: (a) map reading keeps
   CSOM for lists with User fields, (b) Graph mode changes those columns to
   `nvarchar` (new-table schema divergence + migration story), or
   (c) resolve UPN → SharePoint user ID (extra Graph user lookups, slow).
   **No Graph integration until this is decided.**
4. **Delta persistence**: production delta sync needs the token stored per
   destination table — e.g. a nullable `DeltaLink nvarchar(max)` column on
   `Metadata`, written in the same transaction as the data (mirroring the
   checkpoint), plus handling for expired/invalid tokens (fall back to a
   full delta re-scan) and for lists added/renamed.
5. **Deletions in delta**: delta responses include deleted items
   (`@removed` / `deleted` facet). The spike ignores them; production must
   translate them into soft-deletes *within an incremental run* — which
   changes the current "deletions only reconciled by full sync" model and
   needs its own design review.
6. **Throttling**: Graph throttles per app/tenant (429 + `Retry-After`).
   `MaxParallelLists` tuning from the CSOM era does not transfer directly;
   re-tune against the tenant.
7. **Field projection**: Graph `$select` on `fields` is coarse (whole
   `fields` object). The XML column mapping still decides which fields are
   *written*, but payload savings vs CSOM `ViewFields` come from JSON vs XML
   encoding, not projection. Verify payload sizes in the benchmark.

## Live benchmark procedure (operator, needs a tenant)

1. Grant the app registration `Sites.Read.All` (application permission) —
   separate from the CSOM SharePoint scopes.
2. Pick the largest list; run the current CSOM sync and record
   `spo2sql.sharepoint.read` duration + items/sec from telemetry.
3. Run the spike reader against the same list (small harness calling
   `GraphListReader` with `SPOUser` Graph-scope tokens, or temporarily wire
   it behind a flag in a branch) at the same page size; record elapsed,
   pages, bytes received, and 429 count.
4. Diff the produced rows against the CSOM-produced table (counts per
   `SourceItemId`, spot-check lookup/user/url columns).
5. Decide using the criteria below.

## Decision criteria for production integration

Adopt Graph (behind a `SharePoint:UseGraphReader` flag, default off) only if
the benchmark shows **≥30% faster reads** on representative lists **and**
decision 3 (User fields) has an approved answer. Integration then touches:
reader selection in `RefreshSQLLists`, `Metadata.DeltaLink` schema +
transactional write, delta-deletion handling in `SqlSyncStore`, mapping
rules for User/LookupMulti columns, and a re-tuned parallelism profile.
