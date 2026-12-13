<div align="center">

<img src="docs/assets/logo.svg" alt="SPO2SQL logo" width="96" />

# SPO2SQL

**SharePoint Online lists, replicated to SQL Server.**

Streaming · Transactional · Checkpointed sync built for unattended scheduled runs —
incremental watermarks, safe schema evolution, and app-only authentication.

<p>
  <a href="https://github.com/kill74/SPO2SQL/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/kill74/SPO2SQL/actions/workflows/ci.yml/badge.svg" /></a>
  <a href="https://github.com/kill74/SPO2SQL/actions/workflows/codeql.yml"><img alt="CodeQL" src="https://github.com/kill74/SPO2SQL/actions/workflows/codeql.yml/badge.svg" /></a>
  <a href="https://dotnet.microsoft.com/"><img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" /></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-blue.svg" /></a>
  <a href="https://github.com/kill74/SPO2SQL/releases"><img alt="Release" src="https://img.shields.io/github/v/release/kill74/SPO2SQL" /></a>
  <a href="https://kill74.github.io/SPO2SQL/"><img alt="Docs" src="https://img.shields.io/badge/docs-online-brightgreen" /></a>
</p>

<p>
  <a href="https://kill74.github.io/SPO2SQL/"><strong>Documentation site</strong></a> ·
  <a href="https://github.com/kill74/SPO2SQL/releases">Releases</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="docs/OPERATIONS.md">Operations runbook</a> ·
  <a href="CONTRIBUTING.md">Contributing</a> ·
  <a href="https://github.com/kill74/SPO2SQL/stargazers">★ Star</a>
</p>

<img src="docs/assets/demo.gif" alt="Animated SPO2SQL terminal run: --validate-only pre-flight, then an incremental sync of 12 lists into SQL Server, exit 0" width="760" />

</div>

SPO2SQL is a .NET console service that replicates SharePoint Online list data into
SQL Server. It is designed for unattended, scheduled execution: configuration is
validated at startup, every remote call is asynchronous and cancellation-aware, and
the process exit code reflects the outcome of the run.

The synchronizer is built around a small set of guarantees:

- **No silent data loss.** A list's checkpoint is committed in the same SQL
  transaction that applies its data; a failed or cancelled run leaves the previous
  checkpoint intact.
- **Idempotent writes.** Rows are staged and upserted by source item id, so a batch
  can be replayed without creating duplicates.
- **Safe schema evolution.** Destination tables are extended additively; the tool
  never drops or alters existing columns or data.

<div align="center">
  <a href="https://kill74.github.io/SPO2SQL/"><img src="docs/assets/site-screenshot.png" alt="SPO2SQL documentation site" width="760" /></a>
  <br />
  <sub>Documentation site — <a href="https://kill74.github.io/SPO2SQL/">kill74.github.io/SPO2SQL</a></sub>
</div>

---

## Contents

- [Capabilities](#capabilities)
- [Architecture](#architecture)
- [Getting started](#getting-started)
- [Configuration](#configuration)
- [Authentication](#authentication)
- [Synchronization model](#synchronization-model)
- [Observability](#observability)
- [Testing](#testing)
- [CI/CD](#cicd)
- [Security](#security)
- [Known limitations](#known-limitations)
- [Contributing](#contributing)
- [License](#license)

---

## Capabilities

| Area | Behaviour |
| --- | --- |
| Synchronization | Full and incremental runs. Incremental runs query `Modified >=` a persisted UTC watermark. |
| Consistency | Per-list checkpoint written in the same transaction as the data; full runs reconcile deletions with soft deletes. |
| Concurrency | Lists are synchronized in parallel (`Application:MaxParallelLists`, default 8). A session-scoped SQL application lock serializes runs of the same list. |
| Schema management | Tables are created on first run and extended additively. Technical columns (`Snapshot`, `SourceItemId`, `IsDeleted`, `DeletedUtc`, `SyncRunId`) are managed by the tool. |
| Mapping | Per-list and per-column rules for inclusion, exclusion, destination names and SQL types, read from the legacy XML file. |
| Resilience | Exponential backoff with jitter for transient SharePoint/network failures; cancellation rolls back cleanly. |
| Authentication | Certificate-based app-only credentials (recommended, MFA/Conditional Access compatible); username/password remains a legacy fallback. |
| Operations | Startup health checks, `--validate-only` pre-flight, per-run `SyncRuns` history, structured (optional JSON) logging, OpenTelemetry metrics/spans, distinct exit codes (0–5, incl. already-running), failure webhook alerts (`Application:AlertWebhookUrl`). |

---

## Architecture

```mermaid
flowchart LR
    A[Host / Program.cs] --> B[Options validation<br/>IOptions&lt;T&gt;]
    B --> C[SyncSettings<br/>immutable snapshot]
    C --> D[Application<br/>BackgroundService]
    D --> E[HealthChecker]
    D --> F[RefreshSQLLists<br/>orchestration]
    F --> G[SPOUser<br/>MSAL authentication]
    F --> H[SPOList<br/>paged CSOM reads]
    F --> I[SQLInteraction<br/>field mapping + schema]
    I --> J[SqlSyncStore<br/>staging, upsert, checkpoint, lock]
    J --> K[(SQL Server)]
```

The console host owns configuration, dependency injection, logging and exit-status
policy. `SPO2SQL.Core` owns the SharePoint, SQL, credential and mapping logic and
receives a single immutable `SyncSettings` snapshot; it never reads global
configuration itself.

### Repository layout

```text
src/
  SPO2SQL.Console/             Host, options, startup, health checks, CLI setup
  SPO2SQL.Core/
    Configuration/             SyncSettings passed through the sync pipeline
    Security/                  Credential provider chain (environment, DPAPI, configured values)
    SharePoint/                Authentication, paged list access, retry, CAML, health checks
    SqlServer/                 Schema management, staging apply, checkpoint, lock
    Telemetry/                 OpenTelemetry meter and activity source
    XmlConfig/                 Legacy list/column mapping reader
tests/
  SPO2SQL.Core.Tests/          Core unit tests
  SPO2SQL.Console.Tests/       Options, validation and exit-code tests
  SPO2SQL.IntegrationTests/    SQL Server integration tests (opt-in)
docs/                          Configuration, security and modernization notes
```

### Key dependencies

| Concern | Library |
| --- | --- |
| SharePoint access | `Microsoft.SharePointOnline.CSOM` |
| Authentication | `Microsoft.Identity.Client` (MSAL) |
| SQL access | `Microsoft.Data.SqlClient` |
| Hosting, options, logging | `Microsoft.Extensions.*` 10.0 (targets `net10.0`) |
| Windows credential store | `System.Security.Cryptography.ProtectedData` |
| Testing | xUnit, FluentAssertions, NSubstitute, coverlet |

---

## Getting started

### Prerequisites

- .NET 10 runtime — or the .NET SDK 10.0 (pinned through `global.json`) if building
  from source; the Release bundles are framework-dependent publishes
- Network access to the target SharePoint Online site
- SQL Server with `CREATE TABLE` / `ALTER` rights on the destination database
- An app registration with SharePoint application permissions (recommended), or a
  legacy user account

### Download a release binary

No build required: grab `spo2sql-linux-x64.zip` or `spo2sql-win-x64.zip` from
[Releases](https://github.com/kill74/SPO2SQL/releases), unzip it, and run
`SPO2SQL.Console` (`SPO2SQL.Console.exe` on Windows) from that folder — the host
needs the .NET 10 runtime (see Prerequisites). Configure it via
`appsettings.json` next to the executable or `SPO2SQL_`-prefixed environment
variables ([Configuration](#configuration)), then pre-flight with:

```bash
./SPO2SQL.Console --validate-only
```

### Build and test

```bash
dotnet restore SPO2SQL.sln
dotnet build SPO2SQL.sln --no-restore -warnaserror
dotnet test SPO2SQL.sln --no-build --no-restore
dotnet format SPO2SQL.sln --verify-no-changes --no-restore
```

Warnings are treated as errors and nullable reference types are enforced without
blanket suppressions. See [Testing](#testing) for the SQL Server integration suite.

### Run

```bash
dotnet run --project src/SPO2SQL.Console/SPO2SQL.Console.csproj
```

`Application:DailyMode` selects the mode: `true` for incremental sync, `false` for a
full transfer and reconciliation. Exit codes: `0` success, `1` generic failure,
`2` configuration invalid, `3` health-check failure, `4` partial failure (some
lists failed; the rest committed), `5` already-running (another invocation holds a list lock).
Run `--validate-only` as a no-write pre-flight, or `--list=<name>` to sync one list (canary).
See [`docs/OPERATIONS.md`](docs/OPERATIONS.md) for deployment, monitoring and
runbook guidance.

A successful run ends with a per-run summary (and writes one `SyncRuns` history
row per list):

```text
Sync summary: 12/12 list(s) succeeded, 0 failed.
```

---

## Configuration

Configuration is resolved in this order (later sources win):

1. `appsettings.json`
2. `appsettings.{Environment}.json`
3. .NET user secrets
4. Environment variables
5. Environment variables prefixed with `SPO2SQL_`
6. Command-line arguments

```json
{
  "Application": {
    "Name": "SPO2SQL",
    "Version": "2.2.0",
    "LogLevel": "Information",
    "EnableHealthChecks": true,
    "EnableMetrics": true,
    "DailyMode": true,
    "MaxParallelLists": 8,
    "LegacyConfigPath": "XmlConfig/UserConfig.xml",
    "AllowLegacyAuthentication": false,
    "AlertWebhookUrl": ""
  },
  "SharePoint": {
    "SiteUrl": "https://contoso.sharepoint.com/sites/example",
    "Username": "",
    "Password": "",
    "TimeoutSeconds": 120,
    "MaxRetries": 3,
    "InitialRetryDelayMs": 1000,
    "TenantId": "00000000-0000-0000-0000-000000000000",
    "ClientId": "00000000-0000-0000-0000-000000000000",
    "CertificatePath": "/secure/spo2sql.pfx",
    "CertificatePassword": ""
  },
  "Sql": {
    "ConnectionString": "Server=sql01;Database=SPO2SQL;Encrypt=true;TrustServerCertificate=false;Integrated Security=true;",
    "CommandTimeoutSeconds": 300,
    "BatchSize": 500,
    "SharePointPageSize": 500,
    "SqlBulkCopyBatchSize": 500,
    "SoftDeleteRetentionDays": 0,
    "UseAzureIdentity": false,
    "EnforceEncryption": true
  }
}
```

`Sql:BatchSize` is the shared fallback for the SharePoint page size
(`Sql:SharePointPageSize`) and the number of rows sent per staging bulk-copy batch
(`Sql:SqlBulkCopyBatchSize`); set either one explicitly to tune the two independently.
`Application:EnableMetrics` / `Application:EnableTracing` publish the `SPO2SQL`
OpenTelemetry meter and activity source. With `OTEL_EXPORTER_OTLP_ENDPOINT`
set they ship to your collector; console export is development-only
(`Application:EnableConsoleTelemetry`), otherwise stdout stays reserved for logs.

Supply secrets outside source control. For local development:

```bash
dotnet user-secrets set "Sql:ConnectionString" "Server=...;Encrypt=true;" --project src/SPO2SQL.Console
# Every key with placeholders: src/SPO2SQL.Console/secrets.json.template
```

For scheduled jobs:

```bash
export SPO2SQL_SharePoint__TenantId="..."
export SPO2SQL_SharePoint__ClientId="..."
export SPO2SQL_SharePoint__CertificatePath="/secure/spo2sql.pfx"
export SPO2SQL_Sql__ConnectionString="Server=...;Encrypt=true;TrustServerCertificate=false;"
```

On Windows, `dotnet run --project src/SPO2SQL.Console -- --setup-secrets` stores the
username, password and connection string in the current user's DPAPI-protected
store. The legacy environment names `SPO_USERNAME`, `SPO_PASSWORD` and
`SQL_CONNECTION_STRING` are also honoured by the credential provider chain.

### List mappings

List and column mappings come from the XML file referenced by
`Application:LegacyConfigPath`: which lists are processed, their site-relative
paths, destination names and column rules. The file must exist at runtime; a missing
file causes an explicit configuration error. Keep deployment-specific XML outside
source control when it contains infrastructure details. See
[`docs/Configuration/README.md`](docs/Configuration/README.md).

---

## Authentication

| Mode | When to use | Configuration |
| --- | --- | --- |
| **App-only (recommended)** | Unattended jobs, MFA/Conditional Access tenants | `TenantId`, `ClientId`, `CertificatePath` (optional `CertificatePassword`) |
| Username/password (ROPC) | Legacy tenants only; blocked by MFA | `Username`, `Password` |

At least one complete mode must be configured; startup validation fails otherwise.
The app-only scope is `{scheme}://{host}/.default` for the configured site. Tokens
are cached per site, renewed before expiry, and acquired under a lock to avoid races
across concurrent requests.

SQL encryption is enforced by default: `Encrypt=true` and
`TrustServerCertificate=false` are required unless `Sql:EnforceEncryption` is
explicitly disabled.

---

## Synchronization model

Each list is synchronized independently:

1. **Read checkpoint.** The last successful watermark for the table is read from
   `Metadata`.
2. **Read source.** A full read enumerates every page of the list. An incremental
   read filters on `Modified` between the watermark and the run-start timestamp,
   captured before the read so items changed during the run are picked up next time.
   Reads request only the mapped fields and stream page-by-page into staging.
3. **Map columns.** SharePoint fields are mapped to destination columns according
   to the XML configuration and their SQL types.
4. **Stage.** Each page is bulk-copied into a temporary staging table inside the
   write transaction as it is read (bounded memory on large lists).
5. **Apply.** Set-based upsert by `SourceItemId`; on a complete read, rows missing
   from the source are soft-deleted (`IsDeleted` / `DeletedUtc`).
6. **Commit.** The checkpoint is updated in the same transaction and committed with
   the data.

Operational properties:

- Lists are read with explicit paging (`Sql:SharePointPageSize` items per page);
  large lists are not truncated.
- Only additive columns are created. Existing columns, types and rows are never
  altered or removed.
- A failed health check stops the application before any synchronization starts.
- A cancelled run rolls back the active transaction and does not advance the
  checkpoint.

---

## Observability

- Structured logging through `Microsoft.Extensions.Logging`, with a bridge for the
  legacy static logger used by the core library.
- OpenTelemetry meter `SPO2SQL` with per-list counters and duration histograms
  (`spo2sql.lists.synced`, `spo2sql.items.*`, `spo2sql.sync.duration`).
- Spans for each list synchronization, SharePoint read and SQL apply
  (`SPO2SQL` activity source).
- Exporters: OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set; console export is
  development-only (`Application:EnableConsoleTelemetry`).
- One `SyncRuns` history row per list per run (status, counts, duration, error)
  persisted in SQL — see `docs/OPERATIONS.md` for freshness/failure queries.

---

## Testing

| Suite | Command | Scope |
| --- | --- | --- |
| Unit | `dotnet test SPO2SQL.sln` | Mapping, CAML, retry, options, logging, reader conversion |
| SQL integration | `SPO2SQL_TEST_SQL_CONNECTION=... dotnet test tests/SPO2SQL.IntegrationTests` | Staging upsert, checkpoint atomicity, rollback, soft delete, locking, additive migration, reconciliation, drift |
| Live SharePoint (opt-in) | `dotnet test tests/SPO2SQL.LiveTests` (needs `SPO2SQL_LIVE_SP_*` env) | App-only auth token + list metadata/first-page read against a real tenant |

The integration suite needs a SQL Server instance (a container is enough):

```bash
docker run -d --name spo2sql-sql -e ACCEPT_EULA=Y \
  -e MSSQL_SA_PASSWORD='YourStrong!Passw0rd' -p 1433:1433 \
  mcr.microsoft.com/mssql/server:2022-latest

export SPO2SQL_TEST_SQL_CONNECTION="Server=localhost,1433;Database=master;User Id=sa;Password=YourStrong!Passw0rd;TrustServerCertificate=true"
dotnet test tests/SPO2SQL.IntegrationTests
```

Without that variable the integration tests fail loudly rather than passing
without running — set it (e.g. to a Docker SQL Server) to run them. Each run
creates and drops a throwaway database.

---

## CI/CD

GitHub Actions runs on pushes to `main`/`master`/`develop` and on pull requests:

1. Restore (NuGet audit enabled)
2. Build with warnings as errors
3. Formatting verification
4. Unit tests with coverage upload and a minimum-coverage ratchet gate
5. NuGet vulnerability audit

A separate integration job starts SQL Server in Docker and runs the integration
suite. CodeQL analysis is configured independently. GitLab CI mirrors the build,
test, format and audit stages. Dependabot proposes weekly NuGet/GitHub Actions
updates. Pushing a `v*` tag runs the release workflow (per-RID publish bundles
attached to a GitHub release), and pushes touching `docs/**` deploy the
GitHub Pages site.

---

## Security

- Never commit credentials, certificates or connection strings.
- Prefer app-only authentication and least-privilege SQL identities.
- Keep `EnforceEncryption` enabled outside isolated development environments.
- `SharePoint:SiteUrl` must use HTTPS; startup validation rejects plain HTTP.
- The Windows credential store file is ACL-restricted to the current user in
  addition to being DPAPI-encrypted.
- Legacy username/password authentication is blocked by default (`Application:AllowLegacyAuthentication=false`); opting in emits an explicit startup warning.
- Environment-backed secrets survive credential rotation without redeploying
  binaries.
- Stack traces are logged through the structured logger, not written ad-hoc to
  stdout.

See [`docs/SECURITY.md`](docs/SECURITY.md) for the full guidance.

---

## Known limitations

- Incremental runs detect modifications and insertions only. Deletions are
  reconciled by a full sync (`Application:DailyMode=false`), which soft-deletes
  missing items.
- Existing tables keep their original non-unique `SourceItemId` index until
  migrated with `deployment/sql/unique-sourceitemid-index.sql` (de-duplicates,
  then creates the unique filtered index the application creates for new tables).
- Soft-delete retention is opt-in (`Sql:SoftDeleteRetentionDays`, default off);
  historical `SyncRuns` rows are kept indefinitely.
- The Microsoft Graph prototype was evaluated and removed (decision record:
  `docs/GRAPH-SPIKE.md`); CSOM remains the production read path.
- Live SharePoint smoke tests (`tests/SPO2SQL.LiveTests`) are opt-in and run
  weekly in CI only when test-tenant secrets are configured.

---

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md) for setup, standards and the PR checklist.
Work on feature branches; `master` receives changes through reviewed pull requests.
Keep the local validation loop green before opening a PR:

```bash
dotnet build SPO2SQL.sln -warnaserror
dotnet test SPO2SQL.sln
dotnet format SPO2SQL.sln --verify-no-changes
```

---

## License

MIT.
