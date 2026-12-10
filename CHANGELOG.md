# Changelog

All notable changes to SPO2SQL are documented here. The release workflow
publishes notes generated from pull requests for each tag; this file keeps a
curated summary.

## [2.1.0]

### Platform

- Upgraded from .NET 8 (end of life) to **.NET 10 LTS**: target framework,
  `global.json`, `Microsoft.Extensions.*` 10.0, CI/GitLab SDK images.
  Certificate loading switched to `X509CertificateLoader`.
- Migrated the console host to `HostApplicationBuilder`.

### Performance

- SharePoint reads now request only mapped fields (`ViewFields`), including
  the incremental path, which also gained an explicit `RowLimit`.
- List items stream page-by-page into SQL staging inside the apply
  transaction instead of being materialised whole-list in memory.
- Per-page SharePoint retry (no more re-reading from page 0), `Retry-After`
  honoured, per-scope auth token cache, decoupled
  `SharePointPageSize`/`SqlBulkCopyBatchSize`, staging index for large
  batches, removed redundant upsert count query, config-parse and
  ensured-schema caching, metadata fast path, parallel health checks.

### Production readiness

- Distinct exit codes (0 success, 1 generic, 2 configuration, 3 health
  check, 4 partial failure) with a per-run list summary.
- `--validate-only` pre-flight mode (options, XML, certificate, health,
  list access) with no writes.
- Fail-fast legacy XML validation at startup; certificate expiry and
  Tenant/Client GUID validation.
- `SyncRuns` history table (one row per list per run).
- Optional soft-delete retention (`Sql:SoftDeleteRetentionDays`).
- Unique filtered index on `SourceItemId` for new tables, plus
  `deployment/sql/unique-sourceitemid-index.sql` migration for existing ones.
- JSON console logging option; OpenTelemetry console export off by default;
  configurable graceful-shutdown timeout (default 300s).
- SQL transient-error retry around the apply phase (deadlocks, timeouts,
  Azure transient faults).
- Removed the unused data-quality backfill routines (hardcoded tenant
  lists, wrote back to SharePoint, never invoked).
- CI: coverage ratchet gate (7%), Dependabot, release workflow publishing
  per-RID bundles on tags; deployment samples (`deployment/`) and an
  operations runbook (`docs/OPERATIONS.md`).
