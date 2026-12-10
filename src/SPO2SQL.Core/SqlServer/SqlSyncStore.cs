using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SPO2SQL.Logging;

namespace SPO2SQL.SqlServer;

/// <summary>A destination column and its SQL type.</summary>
internal sealed record SqlColumn(string Name, string SqlType);

/// <summary>Everything needed to apply one batch of source items transactionally.</summary>
internal sealed record ApplyRequest
{
    /// <summary>Run-start UTC timestamp written to the Snapshot column.</summary>
    public required DateTime Snapshot { get; init; }

    /// <summary>Checkpoint persisted in the same transaction as the data.</summary>
    public required DateTime Checkpoint { get; init; }

    public required Guid RunId { get; init; }

    /// <summary>Mapped destination columns that have a supported SQL type.</summary>
    public required IReadOnlyList<SqlColumn> Columns { get; init; }

    /// <summary>Destination column to SharePoint internal field name pairs.</summary>
    public required (string Column, string Field)[] Fields { get; init; }

    public required IReadOnlyList<ISyncItem> Items { get; init; }

    public int BatchSize { get; init; } = 500;

    /// <summary>When true, rows no longer present at the source are soft-deleted.</summary>
    public bool FullSync { get; init; }
}

internal sealed record ApplyResult(int Updated, int Inserted, int SoftDeleted);

/// <summary>One durable row of sync history, written after each list apply.</summary>
internal sealed record SyncRunRecord(
    Guid RunId,
    string TableName,
    string? ListName,
    string Mode,
    string Status,
    int ItemsRead,
    int ItemsUpdated,
    int ItemsInserted,
    int SoftDeleted,
    DateTime StartedUtc,
    DateTime? CompletedUtc,
    long DurationMs,
    string? Error);

/// <summary>
/// Owns the SQL Server side of a list synchronization: schema evolution, checkpoint
/// metadata, a distributed lock and the transactional staging-based apply.
/// </summary>
internal sealed class SqlSyncStore
{
    private const string SchemaLockResource = "SPO2SQL:Schema";

    /// <summary>Above this many staged rows, indexing #staging pays for itself in the upsert joins.</summary>
    private const int StagingIndexThreshold = 1000;

    // Columns already verified present (plus the SourceItemId index) for a
    // table in this process, keyed by data source + database + table. A sync
    // run is a short-lived process and the per-table sync lock excludes a
    // concurrent run for the same table, so re-checking sys.columns and the
    // index metadata for every list is pure round-trip overhead.
    private static readonly ConcurrentDictionary<string, string[]> s_ensuredSchemas = new(StringComparer.OrdinalIgnoreCase);

    private readonly SqlConnection _connection;
    private readonly string _tableName;
    private readonly int _commandTimeoutSeconds;

    private SqlTransaction? _transaction;
    private bool _committed;

    public SqlSyncStore(SqlConnection connection, string tableName, int commandTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        _connection = connection;
        _tableName = tableName;
        _commandTimeoutSeconds = commandTimeoutSeconds;
    }

    public string TableName => _tableName;

    private string SafeTable => $"[{Escape(_tableName)}]";

    /// <summary>
    /// Acquires a session-scoped exclusive lock for this table. It is released when
    /// the underlying connection is disposed, preventing two processes from syncing
    /// the same list concurrently.
    /// </summary>
    public async Task AcquireSyncLockAsync(CancellationToken cancellationToken)
    {
        int result = await AcquireAppLockAsync($"SPO2SQL:Sync:{_tableName}", lockTimeoutMs: 0, cancellationToken)
            .ConfigureAwait(false);

        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Another synchronization is already running for table '{_tableName}' " +
                $"(sp_getapplock returned {result.ToString(CultureInfo.InvariantCulture)}).");
        }
    }

    public async Task EnsureMetadataTableAsync(CancellationToken cancellationToken)
    {
        // Fast path: the table already exists (the common case). Checking first
        // avoids serialising every parallel list on the schema lock below.
        await using (SqlCommand check = CreateCommand())
        {
            check.CommandText = "SELECT CASE WHEN OBJECT_ID(N'[Metadata]', N'U') IS NULL OR OBJECT_ID(N'[SyncRuns]', N'U') IS NULL THEN 0 ELSE 1 END";
            object? exists = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (Convert.ToInt32(exists, CultureInfo.InvariantCulture) != 0)
            {
                return;
            }
        }

        // Metadata is shared by every list, so serialise the one-time DDL across
        // concurrent list synchronizations instead of racing on CREATE TABLE.
        int result = await AcquireAppLockAsync(SchemaLockResource, lockTimeoutMs: 30_000, cancellationToken)
            .ConfigureAwait(false);
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Could not acquire the schema lock (sp_getapplock returned {result.ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            await using SqlCommand command = CreateCommand();
            command.CommandText = @"
IF OBJECT_ID(N'[Metadata]', N'U') IS NULL
BEGIN
    CREATE TABLE [Metadata]
    (
        [TableName] nvarchar(255) NOT NULL CONSTRAINT [PK_Metadata] PRIMARY KEY,
        [LastRefreshDate] datetime2 NULL
    );
END

IF OBJECT_ID(N'[SyncRuns]', N'U') IS NULL
BEGIN
    CREATE TABLE [SyncRuns]
    (
        [RunId] uniqueidentifier NOT NULL CONSTRAINT [PK_SyncRuns] PRIMARY KEY,
        [TableName] nvarchar(255) NOT NULL,
        [ListName] nvarchar(255) NULL,
        [Mode] nvarchar(20) NOT NULL,
        [Status] nvarchar(20) NOT NULL,
        [ItemsRead] int NOT NULL,
        [ItemsUpdated] int NOT NULL,
        [ItemsInserted] int NOT NULL,
        [SoftDeleted] int NOT NULL,
        [StartedUtc] datetime2 NOT NULL,
        [CompletedUtc] datetime2 NULL,
        [DurationMs] bigint NOT NULL,
        [Error] nvarchar(4000) NULL
    );
END";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAppLockAsync(SchemaLockResource, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<bool> TableExistsAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = "SELECT CASE WHEN OBJECT_ID(@TableName, N'U') IS NULL THEN 0 ELSE 1 END";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture) != 0;
    }

    public async Task<DateTime?> GetLastSyncDateAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = "SELECT LastRefreshDate FROM Metadata WHERE TableName = @TableName";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = _tableName;
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return ConvertLastSyncValue(result);
    }

    /// <summary>
    /// Table existence and checkpoint in a single round trip. Requires the
    /// [Metadata] table to exist — callers run EnsureMetadataTableAsync first.
    /// </summary>
    public async Task<(bool TableExists, DateTime? LastSync)> GetTableExistsAndLastSyncAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
SELECT CASE WHEN OBJECT_ID(@TableName, N'U') IS NULL THEN 0 ELSE 1 END,
       (SELECT LastRefreshDate FROM Metadata WHERE TableName = @BareTableName)";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        command.Parameters.Add("@BareTableName", SqlDbType.NVarChar, 255).Value = _tableName;

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (false, null);
        }

        bool exists = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0;
        object? lastSync = reader.IsDBNull(1) ? null : reader.GetValue(1);
        return (exists, ConvertLastSyncValue(lastSync));
    }

    private static DateTime? ConvertLastSyncValue(object? result)
    {
        if (result is null or DBNull)
        {
            return null;
        }

        if (result is DateTime value)
        {
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        return DateTime.TryParse(
            result.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out DateTime parsed)
            ? parsed
            : null;
    }

    private string SchemaCacheKey() => $"{_connection.DataSource}|{_connection.Database}|{_tableName}";

    public async Task CreateTableAsync(IReadOnlyList<SqlColumn> columns, CancellationToken cancellationToken)
    {
        var definitions = new List<string>
        {
            $"[{SyncColumns.Snapshot}] datetime2 NULL",
            $"[{SyncColumns.SourceItemId}] int NULL",
            $"[{SyncColumns.IsDeleted}] bit NULL",
            $"[{SyncColumns.DeletedUtc}] datetime2 NULL",
            $"[{SyncColumns.SyncRunId}] uniqueidentifier NULL"
        };
        definitions.AddRange(columns.Select(column => $"[{Escape(column.Name)}] {column.SqlType} NULL"));

        await using SqlCommand command = CreateCommand();
        command.CommandText = $"CREATE TABLE {SafeTable} ({string.Join(", ", definitions)})";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await EnsureSourceItemIdIndexAsync(cancellationToken).ConfigureAwait(false);
        s_ensuredSchemas[SchemaCacheKey()] = new[]
        {
            SyncColumns.Snapshot,
            SyncColumns.SourceItemId,
            SyncColumns.IsDeleted,
            SyncColumns.DeletedUtc,
            SyncColumns.SyncRunId
        }.Concat(columns.Select(column => column.Name)).ToArray();
        Logger.Log(1, "[CreateTable] Successfully created table: " + _tableName);
    }

    /// <summary>
    /// Adds only missing columns. Existing columns, types and rows are never altered.
    /// The first time SourceItemId is added it is backfilled from a legacy ID column,
    /// when present, so old rows can participate in the upsert.
    /// </summary>
    public async Task AddMissingColumnsAsync(IReadOnlyList<SqlColumn> columns, CancellationToken cancellationToken)
    {
        var technical = new[]
        {
            new SqlColumn(SyncColumns.SourceItemId, "int"),
            new SqlColumn(SyncColumns.IsDeleted, "bit"),
            new SqlColumn(SyncColumns.DeletedUtc, "datetime2"),
            new SqlColumn(SyncColumns.SyncRunId, "uniqueidentifier")
        };

        string cacheKey = SchemaCacheKey();
        if (s_ensuredSchemas.TryGetValue(cacheKey, out string[]? ensuredColumns))
        {
            var ensured = new HashSet<string>(ensuredColumns, StringComparer.OrdinalIgnoreCase);
            if (technical.Concat(columns).All(column => ensured.Contains(column.Name)))
            {
                Logger.Log(1, $"[UpdateTableDesign] Schema already ensured for {_tableName}; skipping column check.");
                return;
            }
        }

        HashSet<string> existing = await GetExistingColumnsAsync(cancellationToken).ConfigureAwait(false);

        bool addedSourceItemId = false;
        int added = 0;

        foreach (SqlColumn column in technical.Concat(columns))
        {
            if (existing.Contains(column.Name))
            {
                continue;
            }

            await using SqlCommand command = CreateCommand();
            command.CommandText =
                $"ALTER TABLE {SafeTable} ADD [{Escape(column.Name)}] {column.SqlType} NULL";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            existing.Add(column.Name);
            added++;
            addedSourceItemId |= string.Equals(column.Name, SyncColumns.SourceItemId, StringComparison.OrdinalIgnoreCase);
        }

        if (addedSourceItemId)
        {
            await BackfillSourceItemIdAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureSourceItemIdIndexAsync(cancellationToken).ConfigureAwait(false);
        s_ensuredSchemas[cacheKey] = existing.ToArray();
        Logger.Log(1, $"[UpdateTableDesign] Design update completed. Added columns: {added}");
    }

    /// <summary>
    /// Applies a batch through a staging table inside one transaction: upsert by
    /// SourceItemId, optional soft delete, and the checkpoint update. Nothing is
    /// committed unless every step succeeds.
    /// </summary>
    public Task<ApplyResult> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return ApplyCoreAsync(
            request,
            async innerToken =>
            {
                await BulkCopyToStagingAsync(request, innerToken).ConfigureAwait(false);
                return request.Items.Count;
            },
            cancellationToken);
    }

    /// <summary>
    /// Streaming variant of <see cref="ApplyAsync"/>: each page is bulk-copied
    /// into staging as it arrives (bounding memory on large lists), then the
    /// same single-transaction upsert + checkpoint runs. A failure anywhere
    /// in the stream rolls the whole apply back, exactly like the batch path.
    /// <paramref name="request"/>.Items is ignored by this overload.
    /// </summary>
    public Task<ApplyResult> ApplyPagedAsync(
        ApplyRequest request,
        IAsyncEnumerable<IReadOnlyList<ISyncItem>> pages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pages);

        return ApplyCoreAsync(
            request,
            async innerToken =>
            {
                int total = 0;
                await foreach (IReadOnlyList<ISyncItem> page in pages
                                   .WithCancellation(innerToken)
                                   .ConfigureAwait(false))
                {
                    total += page.Count;
                    await BulkCopyPageToStagingAsync(request, page, innerToken).ConfigureAwait(false);
                }

                return total;
            },
            cancellationToken);
    }

    private async Task<ApplyResult> ApplyCoreAsync(
        ApplyRequest request,
        Func<CancellationToken, Task<int>> bulkCopyAllAsync,
        CancellationToken cancellationToken)
    {
        if (_transaction != null)
        {
            throw new InvalidOperationException("An apply operation is already in progress.");
        }

        _transaction = _connection.BeginTransaction($"{_tableName} TXN");
        _committed = false;

        try
        {
            await CreateStagingAsync(cancellationToken).ConfigureAwait(false);
            int totalItems = await bulkCopyAllAsync(cancellationToken).ConfigureAwait(false);
            await CreateStagingIndexAsync(totalItems, cancellationToken).ConfigureAwait(false);

            (int updated, int inserted) = await ApplyUpsertAsync(request, cancellationToken).ConfigureAwait(false);
            int softDeleted = request.FullSync
                ? await ApplySoftDeleteAsync(request, cancellationToken).ConfigureAwait(false)
                : 0;

            await SaveCheckpointAsync(request.Checkpoint, cancellationToken).ConfigureAwait(false);

            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _committed = true;

            Logger.Log(1, $"[Apply] Committed. Updated: {updated}, Inserted: {inserted}, Soft-deleted: {softDeleted}");
            return new ApplyResult(updated, inserted, softDeleted);
        }
        catch
        {
            if (!_committed)
            {
                try
                {
                    await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    Logger.LogError("[Apply] Failed to roll back transaction", rollbackException);
                }
            }

            throw;
        }
        finally
        {
            _transaction.Dispose();
            _transaction = null;
        }
    }

    private async Task CreateStagingAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $"DROP TABLE IF EXISTS #staging; SELECT TOP (0) * INTO #staging FROM {SafeTable};";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task BulkCopyToStagingAsync(ApplyRequest request, CancellationToken cancellationToken) =>
        BulkCopyPageToStagingAsync(request, request.Items, cancellationToken);

    private async Task BulkCopyPageToStagingAsync(
        ApplyRequest request,
        IReadOnlyList<ISyncItem> items,
        CancellationToken cancellationToken)
    {
        using var bulkCopy = new SqlBulkCopy(_connection, SqlBulkCopyOptions.Default, _transaction)
        {
            DestinationTableName = "#staging",
            BatchSize = request.BatchSize,
            BulkCopyTimeout = _commandTimeoutSeconds,
            EnableStreaming = true
        };

        bulkCopy.ColumnMappings.Add(SyncColumns.Snapshot, SyncColumns.Snapshot);
        bulkCopy.ColumnMappings.Add(SyncColumns.SourceItemId, SyncColumns.SourceItemId);
        foreach ((string column, string _) in request.Fields)
        {
            bulkCopy.ColumnMappings.Add(column, column);
        }

        using var reader = new ListItemDataReader(items, request.Fields, request.Snapshot, request.Columns);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private async Task CreateStagingIndexAsync(int itemCount, CancellationToken cancellationToken)
    {
        if (itemCount < StagingIndexThreshold)
        {
            return;
        }

        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText =
            $"CREATE INDEX [IX_staging_{SyncColumns.SourceItemId}] ON #staging ([{SyncColumns.SourceItemId}]);";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Updated, int Inserted)> ApplyUpsertAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        var setClauses = request.Columns
            .Select(column => $"t.[{Escape(column.Name)}] = s.[{Escape(column.Name)}]")
            .ToList();
        setClauses.Add($"t.[{SyncColumns.Snapshot}] = @snapshot");
        setClauses.Add($"t.[{SyncColumns.IsDeleted}] = 0");
        setClauses.Add($"t.[{SyncColumns.DeletedUtc}] = NULL");
        setClauses.Add($"t.[{SyncColumns.SyncRunId}] = @runId");

        var insertColumns = new List<string>
        {
            $"[{SyncColumns.SourceItemId}]",
            $"[{SyncColumns.Snapshot}]",
            $"[{SyncColumns.IsDeleted}]",
            $"[{SyncColumns.DeletedUtc}]",
            $"[{SyncColumns.SyncRunId}]"
        };
        insertColumns.AddRange(request.Columns.Select(column => $"[{Escape(column.Name)}]"));

        var selectValues = new List<string>
        {
            $"s.[{SyncColumns.SourceItemId}]",
            "@snapshot",
            "0",
            "NULL",
            "@runId"
        };
        selectValues.AddRange(request.Columns.Select(column => $"s.[{Escape(column.Name)}]"));

        // UPDATE and INSERT run as separate commands so each reports its own
        // affected-row count. (Previously a separate COUNT ... NOT EXISTS query
        // duplicated the INSERT's anti-join just to derive these numbers.)
        await using SqlCommand updateCommand = CreateCommand(_transaction);
        updateCommand.CommandText = $@"
UPDATE t SET {string.Join(", ", setClauses)}
FROM {SafeTable} AS t
INNER JOIN #staging AS s ON s.[{SyncColumns.SourceItemId}] = t.[{SyncColumns.SourceItemId}];";
        AddRunParameters(updateCommand, request);
        int updated = await updateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using SqlCommand insertCommand = CreateCommand(_transaction);
        insertCommand.CommandText = $@"
INSERT INTO {SafeTable} ({string.Join(", ", insertColumns)})
SELECT {string.Join(", ", selectValues)}
FROM #staging AS s
WHERE NOT EXISTS (
    SELECT 1 FROM {SafeTable} AS t
    WHERE t.[{SyncColumns.SourceItemId}] = s.[{SyncColumns.SourceItemId}]);";
        AddRunParameters(insertCommand, request);
        int inserted = await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return (updated, inserted);
    }

    private async Task<int> ApplySoftDeleteAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $@"
UPDATE t SET
    t.[{SyncColumns.IsDeleted}] = 1,
    t.[{SyncColumns.DeletedUtc}] = @snapshot,
    t.[{SyncColumns.Snapshot}] = @snapshot,
    t.[{SyncColumns.SyncRunId}] = @runId
FROM {SafeTable} AS t
WHERE ISNULL(t.[{SyncColumns.IsDeleted}], 0) = 0
  AND t.[{SyncColumns.SourceItemId}] IS NOT NULL
  AND NOT EXISTS (
      SELECT 1 FROM #staging AS s
      WHERE s.[{SyncColumns.SourceItemId}] = t.[{SyncColumns.SourceItemId}]);";
        AddRunParameters(command, request);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveCheckpointAsync(DateTime checkpoint, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = @"
UPDATE Metadata SET LastRefreshDate = @checkpoint WHERE TableName = @tableName;
IF @@ROWCOUNT = 0
    INSERT INTO Metadata (TableName, LastRefreshDate) VALUES (@tableName, @checkpoint);";
        command.Parameters.Add("@checkpoint", SqlDbType.DateTime2).Value = checkpoint;
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = _tableName;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends one sync-history row. Runs outside the apply transaction: the
    /// history is operational data and must never fail (or roll back) a sync
    /// that already committed — callers decide how to handle failures here.
    /// </summary>
    public async Task RecordSyncRunAsync(SyncRunRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
INSERT INTO [SyncRuns]
    ([RunId], [TableName], [ListName], [Mode], [Status], [ItemsRead], [ItemsUpdated],
     [ItemsInserted], [SoftDeleted], [StartedUtc], [CompletedUtc], [DurationMs], [Error])
VALUES
    (@runId, @tableName, @listName, @mode, @status, @itemsRead, @itemsUpdated,
     @itemsInserted, @softDeleted, @startedUtc, @completedUtc, @durationMs, @error)";

        command.Parameters.Add("@runId", SqlDbType.UniqueIdentifier).Value = record.RunId;
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = record.TableName;
        command.Parameters.Add("@listName", SqlDbType.NVarChar, 255).Value =
            string.IsNullOrWhiteSpace(record.ListName) ? DBNull.Value : record.ListName;
        command.Parameters.Add("@mode", SqlDbType.NVarChar, 20).Value = record.Mode;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value = record.Status;
        command.Parameters.Add("@itemsRead", SqlDbType.Int).Value = record.ItemsRead;
        command.Parameters.Add("@itemsUpdated", SqlDbType.Int).Value = record.ItemsUpdated;
        command.Parameters.Add("@itemsInserted", SqlDbType.Int).Value = record.ItemsInserted;
        command.Parameters.Add("@softDeleted", SqlDbType.Int).Value = record.SoftDeleted;
        command.Parameters.Add("@startedUtc", SqlDbType.DateTime2).Value = record.StartedUtc;
        command.Parameters.Add("@completedUtc", SqlDbType.DateTime2).Value =
            record.CompletedUtc is DateTime completed ? completed : DBNull.Value;
        command.Parameters.Add("@durationMs", SqlDbType.BigInt).Value = record.DurationMs;
        command.Parameters.Add("@error", SqlDbType.NVarChar, 4000).Value =
            string.IsNullOrWhiteSpace(record.Error)
                ? DBNull.Value
                : record.Error.Length > 4000 ? record.Error[..4000] : record.Error;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Hard-deletes soft-deleted rows older than the retention window.
    /// Returns 0 immediately when retention is disabled (days &lt;= 0).
    /// </summary>
    public async Task<int> DeleteExpiredSoftDeletedAsync(int retentionDays, DateTime utcNow, CancellationToken cancellationToken)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        await using SqlCommand command = CreateCommand();
        command.CommandText = $@"
DELETE FROM {SafeTable}
WHERE [{SyncColumns.IsDeleted}] = 1
  AND [{SyncColumns.DeletedUtc}] IS NOT NULL
  AND [{SyncColumns.DeletedUtc}] < @cutoff";
        command.Parameters.Add("@cutoff", SqlDbType.DateTime2).Value = utcNow.AddDays(-retentionDays);

        int deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (deleted > 0)
        {
            Logger.LogInformation($"[Retention] Hard-deleted {deleted} expired soft-deleted row(s) from {_tableName}.");
        }

        return deleted;
    }

    private static void AddRunParameters(SqlCommand command, ApplyRequest request)
    {
        command.Parameters.Add("@snapshot", SqlDbType.DateTime2).Value = request.Snapshot;
        command.Parameters.Add("@runId", SqlDbType.UniqueIdentifier).Value = request.RunId;
    }

    private async Task<HashSet<string>> GetExistingColumnsAsync(CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using SqlCommand command = CreateCommand();
        command.CommandText = "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@TableName)";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private async Task BackfillSourceItemIdAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = $@"
IF COL_LENGTH(@tableName, N'ID') IS NOT NULL
BEGIN
    UPDATE {SafeTable}
    SET [{SyncColumns.SourceItemId}] = TRY_CONVERT(int, [ID])
    WHERE [{SyncColumns.SourceItemId}] IS NULL AND [ID] IS NOT NULL;
END";
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureSourceItemIdIndexAsync(CancellationToken cancellationToken)
    {
        string indexName = $"IX_{_tableName}_{SyncColumns.SourceItemId}";
        if (indexName.Length > 128)
        {
            indexName = indexName[..128];
        }

        await using SqlCommand command = CreateCommand();
        command.CommandText = $@"
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(@tableName) AND name = @indexName)
BEGIN
    CREATE UNIQUE INDEX [{Escape(indexName)}] ON {SafeTable} ([{SyncColumns.SourceItemId}])
    WHERE [{SyncColumns.SourceItemId}] IS NOT NULL;
END";
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        command.Parameters.Add("@indexName", SqlDbType.NVarChar, 128).Value = indexName;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> AcquireAppLockAsync(string resource, int lockTimeoutMs, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
DECLARE @result int;
EXEC @result = sp_getapplock
    @Resource = @resource,
    @LockMode = 'Exclusive',
    @LockOwner = 'Session',
    @LockTimeout = @lockTimeout;
SELECT @result;";
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@lockTimeout", SqlDbType.Int).Value = lockTimeoutMs;

        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task ReleaseAppLockAsync(string resource, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = "EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';";
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = resource;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private SqlCommand CreateCommand(SqlTransaction? transaction = null)
    {
        SqlCommand command = _connection.CreateCommand();
        command.CommandTimeout = _commandTimeoutSeconds;
        command.Transaction = transaction;
        return command;
    }

    private static string Escape(string identifier) => identifier.Replace("]", "]]", StringComparison.Ordinal);
}
