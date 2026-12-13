using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SPO2SQL.Configuration;
using SPO2SQL.Logging;
using SPO2SQL.SharePoint;
using SPO2SQL.Telemetry;
using SPO2SQL.XmlConfig;

namespace SPO2SQL.SqlServer;

/// <summary>
/// Thrown after all lists were attempted when at least one list failed.
/// Lists that succeeded are already committed (per-list transactions), so the
/// host maps this to its own exit code instead of a generic failure.
/// </summary>
internal sealed class SyncPartialFailureException(string message, int failedLists, int totalLists)
    : InvalidOperationException(message)
{
    public int FailedLists { get; } = failedLists;

    public int TotalLists { get; } = totalLists;
}

internal sealed class RefreshSQLLists
{
    public static async Task SPOtoSQLUpdateAsync(
        SyncSettings settings,
        bool daily,
        string? listFilter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Logger.Log(2, "SPOtoSQLUpdate: Starting SPO to SQL update. Daily: " + daily);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var user = SPOUserFactory.Create(settings);

            var listConfigs = ConfigurationReader.GetListConfigurations();
            var activeLists = listConfigs?
                .Where(kvp => !kvp.Value.Ignore &&
                    (string.IsNullOrWhiteSpace(listFilter) ||
                     string.Equals(kvp.Key, listFilter, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Value.SharepointList.Trim('/'), listFilter.Trim('/'), StringComparison.OrdinalIgnoreCase)))
                .ToArray() ?? [];

            if (!string.IsNullOrWhiteSpace(listFilter) && activeLists.Length == 0)
            {
                throw new InvalidOperationException(
                    $"List filter '{listFilter}' does not match any active list in the XML configuration.");
            }

            int failedLists = 0;
            int lockHeldLists = 0;

            await Parallel.ForEachAsync(
                activeLists,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, settings.MaxParallelLists),
                    CancellationToken = cancellationToken
                },
                async (kvp, token) =>
                {
                    var listName = kvp.Key;
                    string ctxURL = kvp.Value.SharepointList;
                    Logger.Log(1, $"SPOtoSQLUpdate: Processing list: {listName} with URL: {ctxURL}");

                    try
                    {
                        await RefreshListsSQLAsync(listName, ctxURL, settings, user, daily, token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.Log(2, $"SPOtoSQLUpdate: Cancelled while processing list '{listName}'.");
                        throw;
                    }
                    catch (SyncLockHeldException ex)
                    {
                        // Another run is already syncing this list: not a
                        // failure of this invocation, but it did no work.
                        Interlocked.Increment(ref lockHeldLists);
                        Logger.LogWarning(
                            $"SPOtoSQLUpdate: List '{listName}' is already being synchronized by another run; skipping. ({ex.Message})");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failedLists);
                        Logger.LogError($"SPOtoSQLUpdate: Exception while updating list '{listName}'.", ex);
                    }
                }).ConfigureAwait(false);

            Logger.LogInformation(
                $"Sync summary: {activeLists.Length - failedLists}/{activeLists.Length} list(s) succeeded, {failedLists} failed.");

            if (failedLists > 0)
            {
                throw new SyncPartialFailureException(
                    $"Synchronization failed for {failedLists} of {activeLists.Length} configured list(s).",
                    failedLists,
                    activeLists.Length);
            }

            if (lockHeldLists > 0)
            {
                throw new SyncLockHeldException(
                    $"{lockHeldLists} of {activeLists.Length} configured list(s) are already being " +
                    "synchronized by another run; this invocation did no work for them.");
            }
        }
        catch (OperationCanceledException)
        {
            Logger.Log(2, "SPOtoSQLUpdate: Operation was cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError("SPOtoSQLUpdate: FATAL ERROR - Exception during SPO to SQL update process.", ex);
            throw;
        }

        Logger.Log(2, "SPOtoSQLUpdate: SPO to SQL update completed.");
    }

    public static async Task RefreshListsSQLAsync(
        string listName,
        string ctxURL,
        SyncSettings settings,
        SPOUser user,
        bool daily,
        CancellationToken cancellationToken = default)
    {
        using Activity? activity = SyncTracing.Source.StartActivity("spo2sql.sync.list", ActivityKind.Internal);
        activity?.SetTag(SyncTracing.ListTag, listName);
        activity?.SetTag(SyncTracing.ModeTag, daily ? "incremental" : "full");

        var statistics = new OperationStatistics { StartTime = DateTime.UtcNow };
        bool applyStarted = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Logger.Log(1, $"RefreshListsSQL: Initializing SPO list for: {listName}");

            using var spoList = new SPOList
            {
                Site = ctxURL,
                SPOUser = user,
                Name = listName,
                PageSize = settings.SharePointPageSize,
                TimeoutSeconds = settings.SharePointTimeoutSeconds,
                MaxRetries = settings.MaxRetries,
                InitialRetryDelayMs = settings.InitialRetryDelayMs
            };

            await using var sqlInteraction = new SQLInteraction
            {
                List = spoList,
                DailyMode = daily,
                CommandTimeoutSeconds = settings.CommandTimeoutSeconds,
                BatchSize = settings.SqlBulkCopyBatchSize,
                SoftDeleteRetentionDays = settings.SoftDeleteRetentionDays,
                ConnectionString = settings.SqlConnectionString,
                UseAzureIdentityForSql = settings.UseAzureIdentityForSql,
                ApplyCommandTimeoutSeconds = settings.ApplyCommandTimeoutSeconds,
                AllowEmptyFullSync = settings.AllowEmptyFullSync,
                MaxRetries = settings.MaxRetries,
                InitialRetryDelayMs = settings.InitialRetryDelayMs,
                CancellationToken = cancellationToken
            };

            // Backstop retry for connection/schema/context setup in BuildAsync.
            // SharePoint page reads already retry per page (SPOList) and the SQL
            // apply retries transient faults (SQLInteraction), so this only
            // fires when setup itself fails transiently.
            var retryPolicy = new RetryPolicy(settings.MaxRetries, settings.InitialRetryDelayMs);
            await retryPolicy.ExecuteWithRetryAsync(
                () => sqlInteraction.BuildAsync(),
                cancellationToken,
                $"Build SQL interaction for '{listName}'").ConfigureAwait(false);

            applyStarted = true;

            if (daily)
            {
                Logger.Log(2, "RefreshListsSQL: Performing daily update...");
                await sqlInteraction.DailyUpdateAsync().ConfigureAwait(false);
            }
            else
            {
                Logger.Log(2, "RefreshListsSQL: Performing current time update...");
                await sqlInteraction.CurrentTimeUpdateAsync().ConfigureAwait(false);
            }

            statistics.TotalItemsProcessed = sqlInteraction.ItemsRead;
            statistics.SuccessfulUpdates = sqlInteraction.ProcessedItems;
            statistics.FailedUpdates = sqlInteraction.FailedItems;
            statistics.EndTime = DateTime.UtcNow;

            if (settings.EnableMetrics)
            {
                Logger.LogInformation($"[Metrics] List '{listName}': {statistics}");
                SyncMetrics.Record(statistics, listName, daily);
            }

            Logger.Log(2, $"RefreshListsSQL: Update for list '{listName}' completed.");
        }

        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            Logger.LogError($"RefreshListsSQL: FATAL ERROR updating list '{listName}'.", ex);

            if (statistics.EndTime == default)
            {
                statistics.EndTime = DateTime.UtcNow;
            }

            if (settings.EnableMetrics)
            {
                SyncMetrics.RecordFailure(statistics, listName, daily);
            }

            // Apply failures already write their own SyncRuns row inside
            // SQLInteraction; build/setup failures (before the apply) would
            // otherwise leave no history at all. Record those here.
            if (!applyStarted)
            {
                statistics.EndTime = DateTime.UtcNow;
                await TryRecordBuildFailureAsync(settings, listName, daily, statistics, ex, cancellationToken)
                    .ConfigureAwait(false);
            }

            throw;
        }
    }

    private static async Task TryRecordBuildFailureAsync(
        SyncSettings settings,
        string listName,
        bool daily,
        OperationStatistics statistics,
        Exception error,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await SqlConnectionFactory.CreateOpenConnectionAsync(
                settings.SqlConnectionString, settings.UseAzureIdentityForSql, cancellationToken).ConfigureAwait(false);

            var store = new SqlSyncStore(
                connection,
                SQLInteraction.ToPascalCase(listName, false),
                settings.CommandTimeoutSeconds,
                settings.ApplyCommandTimeoutSeconds);
            await store.EnsureMetadataTableAsync(cancellationToken).ConfigureAwait(false);
            await store.RecordSyncRunAsync(
                new SyncRunRecord(
                    Guid.NewGuid(),
                    store.TableName,
                    listName,
                    daily ? "Incremental" : "Full",
                    "Failed",
                    0, 0, 0, 0,
                    statistics.StartTime,
                    statistics.EndTime,
                    (long)statistics.Duration.TotalMilliseconds,
                    error.Message),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception recordException)
        {
            Logger.LogError("[RefreshListsSQL] Failed to record build-failure history row", recordException);
        }
    }
}
