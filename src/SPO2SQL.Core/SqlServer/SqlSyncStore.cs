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

/// <summary>
/// Owns the SQL Server side of a list synchronization: schema evolution, checkpoint
/// metadata, a distributed lock and the transactional staging-based apply.
/// </summary>
internal sealed class SqlSyncStore
{
    private const string SchemaLockResource = "SPO2SQL:Schema";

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
        Logger.Log(1, "[CreateTable] Successfully created table: " + _tableName);
    }

    /// <summary>
    /// Adds only missing columns. Existing columns, types and rows are never altered.
    /// The first time SourceItemId is added it is backfilled from a legacy ID column,
    /// when present, so old rows can participate in the upsert.
    /// </summary>
    public async Task AddMissingColumnsAsync(IReadOnlyList<SqlColumn> columns, CancellationToken cancellationToken)
    {
        HashSet<string> existing = await GetExistingColumnsAsync(cancellationToken).ConfigureAwait(false);

        var technical = new[]
        {
            new SqlColumn(SyncColumns.SourceItemId, "int"),
            new SqlColumn(SyncColumns.IsDeleted, "bit"),
            new SqlColumn(SyncColumns.DeletedUtc, "datetime2"),
            new SqlColumn(SyncColumns.SyncRunId, "uniqueidentifier")
        };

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
        Logger.Log(1, $"[UpdateTableDesign] Design update completed. Added columns: {added}");
    }

    /// <summary>
    /// Applies a batch through a staging table inside one transaction: upsert by
    /// SourceItemId, optional soft delete, and the checkpoint update. Nothing is
    /// committed unless every step succeeds.
    /// </summary>
    public async Task<ApplyResult> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_transaction != null)
        {
            throw new InvalidOperationException("An apply operation is already in progress.");
        }

        _transaction = _connection.BeginTransaction($"{_tableName} TXN");
        _committed = false;

        try
        {
            await CreateStagingAsync(cancellationToken).ConfigureAwait(false);
            await BulkCopyToStagingAsync(request, cancellationToken).ConfigureAwait(false);

            int updated = await ApplyUpsertAsync(request, cancellationToken).ConfigureAwait(false);
            int softDeleted = request.FullSync
                ? await ApplySoftDeleteAsync(request, cancellationToken).ConfigureAwait(false)
                : 0;

            await SaveCheckpointAsync(request.Checkpoint, cancellationToken).ConfigureAwait(false);

            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _committed = true;

            Logger.Log(1, $"[Apply] Committed. Updated: {updated}, Inserted: {request.Items.Count - updated}, Soft-deleted: {softDeleted}");
            return new ApplyResult(updated, Math.Max(0, request.Items.Count - updated), softDeleted);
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

    private async Task BulkCopyToStagingAsync(ApplyRequest request, CancellationToken cancellationToken)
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

        using var reader = new ListItemDataReader(request.Items, request.Fields, request.Snapshot);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ApplyUpsertAsync(ApplyRequest request, CancellationToken cancellationToken)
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

        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $@"
UPDATE t SET {string.Join(", ", setClauses)}
FROM {SafeTable} AS t
INNER JOIN #staging AS s ON s.[{SyncColumns.SourceItemId}] = t.[{SyncColumns.SourceItemId}];

INSERT INTO {SafeTable} ({string.Join(", ", insertColumns)})
SELECT {string.Join(", ", selectValues)}
FROM #staging AS s
WHERE NOT EXISTS (
    SELECT 1 FROM {SafeTable} AS t
    WHERE t.[{SyncColumns.SourceItemId}] = s.[{SyncColumns.SourceItemId}]);";
        AddRunParameters(command, request);

        // Count first: after the upsert every staged row exists in the destination.
        await using SqlCommand countCommand = CreateCommand(_transaction);
        countCommand.CommandText = $@"
SELECT COUNT(*) FROM #staging AS s
WHERE NOT EXISTS (
    SELECT 1 FROM {SafeTable} AS t
    WHERE t.[{SyncColumns.SourceItemId}] = s.[{SyncColumns.SourceItemId}]);";
        int inserted = Convert.ToInt32(
            await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return request.Items.Count - inserted;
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
    CREATE INDEX [{Escape(indexName)}] ON {SafeTable} ([{SyncColumns.SourceItemId}]);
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
