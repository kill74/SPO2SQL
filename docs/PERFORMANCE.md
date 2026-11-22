# Performance notes

## Where the time goes

SPO2SQL is **I/O-bound**, not CPU-bound. A sync run spends its time in:

1. SharePoint Online REST calls (`ClientContext.ExecuteQueryAsync`), one per paged read.
2. `SqlBulkCopy` writes to SQL Server.
3. SQL schema/metadata queries on first run or when new columns appear.

The managed computation between those calls — field value conversion and row
materialization — is comparatively cheap. A native (C++/P-Invoke) implementation
of those conversions would have to marshal SharePoint objects
(`FieldUserValue`, `FieldLookupValue`, `ContentTypeId`, ...) across the managed/
native boundary **once per field per row**. That marshalling cost outweighs the
work being performed, so a C++ hot path would make the tool slower, not faster.

WinRT / C++/CLI are Windows-only and are not an option for the Linux build/test
environment. P/Invoke to a native `.so` is possible but, for the reasons above,
is not worth the deployment complexity here.

If profiling ever shows CPU-bound work dominating, the right next step is to
profile with `dotnet-trace` / `dotnet-counters` first and only then port the
specific hot method that actually shows up.

## Optimizations applied

- **`Sql:BatchSize` default raised from 80 to 500** (`SqlOptions`,
  `SyncSettings`, `appsettings.json`). The same value controls both the
  SharePoint page size and the `SqlBulkCopy` batch size. Larger batches cut SQL
  round trips and network overhead substantially for large lists while keeping
  the write transaction short. The configured range is 10–1000; tune per tenant.
- **Flattened column/field mappings** in `SQLInteraction.BuildDictionary` into a
  contiguous array reused by every row. `BuildInsertBatch` now iterates that
  array with an index instead of re-enumerating `FNDictionary` for each row.
- **Reused a single value buffer** for `DataRowCollection.Add`, avoiding a fresh
  `object[]` allocation per row.
- **Removed per-row LINQ iterator allocations** in `ConvertFieldValue`:
  multi-value user/lookup fields are joined with a `StringBuilder` loop instead
  of `Select` + `string.Join`.
- **Batched the schema-evolution lookup** in `UpdateTableDesignAsync`: all
  existing column names are read with one `INFORMATION_SCHEMA.COLUMNS` query
  instead of one `COUNT(*)` per column, removing N-1 SQL round trips on wide
  lists.
- **`Application:MaxParallelLists` default raised from 4 to 8.** Independent
  lists are synchronized in parallel; the existing retry policy absorbs
  SharePoint throttling (HTTP 429) if the tenant pushes back.
- **`SqlBulkCopy` now consumes a forward-only `IDataReader`** instead of a fully
  materialized `DataTable`. The `DataTable` duplicated every item's field values
  in memory right before the write; the reader converts one row at a time. Peak
  memory during the bulk-copy phase is now roughly one row instead of the whole
  list.
- **SharePoint site metadata cached per site URL.** Every list still uses its own
  `ClientContext` (CSOM contexts are not thread-safe), but only the first list
  pointing at a site pays the extra `Load(web, Title/Url)` round trip. With 8
  concurrent lists on one site this removes 7 redundant server calls.

## Further tuning knobs (no code change required)

- `Application:MaxParallelLists` (default 8): raise for many small lists; lower
  for a few very large ones to avoid throttling SharePoint.
- `SharePoint:TimeoutSeconds` / `MaxRetries` / `InitialRetryDelayMs`: tune for
  tenant throttling behaviour.
- SQL Server memory and max degree of parallelism are server-side settings; set
  them based on the instance's workload rather than in the client.
