using Microsoft.Data.SqlClient;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

public class HealthChecker
{
    private readonly int _verbosity;

    /// <summary>CSOM request timeout in seconds for SharePoint probes.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Probe SQL with Entra ID tokens instead of connection-string credentials.</summary>
    public bool UseAzureIdentity { get; set; }

    public class HealthCheckResult
    {
        public bool IsHealthy { get; set; } = true;
        public List<string> Warnings { get; set; } = [];
        public List<string> Errors { get; set; } = [];

        public override string ToString()
        {
            var status = IsHealthy ? "HEALTHY" : "UNHEALTHY";
            var result = $"Health Status: {status}";

            if (Errors.Count > 0)
            {
                result += $"\nErrors ({Errors.Count}):";
                result = Errors.Aggregate(result, (current, error) => current + $"\n  ✗ {error}");
            }

            if (Warnings.Count > 0)
            {
                result += $"\nWarnings ({Warnings.Count}):";
                result = Warnings.Aggregate(result, (current, warning) => current + $"\n  ⚠ {warning}");
            }

            return result;
        }
    }

    public HealthChecker(int verbosity = 0)
    {
        _verbosity = verbosity;
    }

    public async Task<HealthCheckResult> PerformHealthCheckAsync(
        SPOUser spoUser,
        string sharePointUrl,
        string sqlConnectionString,
        CancellationToken cancellationToken = default)
    {
        var result = new HealthCheckResult();

        if (_verbosity >= 2)
        {
            Logger.Log(2, "Starting health checks...");
        }

        ValidateSPOUserCredentials(spoUser, result);

        // Independent checks: run concurrently. Result list mutation is
        // serialised by AddError/AddWarning below.
        Task sharePointCheck = ValidateSharePointConnectivityAsync(spoUser, sharePointUrl, result, cancellationToken);
        Task sqlCheck = ValidateSqlConnectivityAsync(sqlConnectionString, result, cancellationToken);
        await Task.WhenAll(sharePointCheck, sqlCheck).ConfigureAwait(false);

        result.IsHealthy = result.Errors.Count == 0;

        if (_verbosity >= 1)
        {
            Logger.Log(1, result.ToString());
        }

        return result;
    }

    private static void ValidateSPOUserCredentials(SPOUser? spoUser, HealthCheckResult result)
    {
        if (spoUser == null)
        {
            result.Errors.Add("SPOUser is null - SharePoint credentials not initialized.");
            return;
        }

        if (string.IsNullOrWhiteSpace(spoUser.Username))
        {
            result.Errors.Add("SharePoint username is empty or null.");
        }
    }

    // The connectivity checks run concurrently and both append to the result;
    // List<T> is not thread-safe, so serialise mutation per list.
    private static void AddError(HealthCheckResult result, string message)
    {
        lock (result.Errors)
        {
            result.Errors.Add(message);
        }
    }

    private static void AddWarning(HealthCheckResult result, string message)
    {
        lock (result.Warnings)
        {
            result.Warnings.Add(message);
        }
    }

    private async Task ValidateSharePointConnectivityAsync(
        SPOUser spoUser,
        string sharePointUrl,
        HealthCheckResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sharePointUrl))
            {
                AddError(result, "SharePoint URL is not configured.");
                return;
            }

            if (!sharePointUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !sharePointUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "SharePoint URL must start with http:// or https://");
                return;
            }

            using var clientContext = new ClientContext(sharePointUrl);
            if (TimeoutSeconds > 0)
            {
                clientContext.RequestTimeout = TimeoutSeconds * 1000;
            }

            spoUser.ApplyAuthentication(clientContext, sharePointUrl);

            var web = clientContext.Web;
            clientContext.Load(web, w => w.Title);

            try
            {
                await clientContext.ExecuteQueryWithCancellationAsync(cancellationToken).ConfigureAwait(false);
                if (_verbosity >= 3)
                {
                    Logger.Log(3, $"✓ SharePoint connectivity verified. Site: {web.Title}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AddError(result, $"SharePoint connection failed: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            AddError(result, $"SharePoint validation error: {ex.Message}");
        }
    }

    private async Task ValidateSqlConnectivityAsync(
        string sqlConnectionString,
        HealthCheckResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sqlConnectionString))
            {
                AddWarning(result, "SQL connection string is empty. SQL operations will fail if attempted.");
                return;
            }

            await using var connection = await SqlServer.SqlConnectionFactory.CreateOpenConnectionAsync(
                sqlConnectionString, UseAzureIdentity, cancellationToken).ConfigureAwait(false);

            if (_verbosity >= 3)
            {
                Logger.Log(3, "✓ SQL Server connectivity verified.");
            }
        }
        catch (SqlException sqlEx)
        {
            AddError(result, $"SQL connectivity failed: {sqlEx.Message}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddError(result, $"SQL validation error: {ex.Message}");
        }
    }

    public async Task<HealthCheckResult> ValidateListAccessAsync(
        SPOUser spoUser,
        string sharePointUrl,
        string listName,
        CancellationToken cancellationToken = default)
    {
        var result = new HealthCheckResult();

        try
        {
            if (string.IsNullOrWhiteSpace(listName))
            {
                result.Errors.Add("List name cannot be empty.");
                result.IsHealthy = false;
                return result;
            }

            if (string.IsNullOrWhiteSpace(sharePointUrl))
            {
                result.Errors.Add("SharePoint URL cannot be empty.");
                result.IsHealthy = false;
                return result;
            }

            using var clientContext = new ClientContext(sharePointUrl);
            if (TimeoutSeconds > 0)
            {
                clientContext.RequestTimeout = TimeoutSeconds * 1000;
            }

            spoUser?.ApplyAuthentication(clientContext, sharePointUrl);

            var list = clientContext.Web.Lists.GetByTitle(listName);
            clientContext.Load(list, l => l.Title, l => l.ItemCount);

            try
            {
                await clientContext.ExecuteQueryWithCancellationAsync(cancellationToken).ConfigureAwait(false);
                if (_verbosity >= 3)
                {
                    Logger.Log(3, $"✓ List '{listName}' is accessible ({list.ItemCount} items)");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Cannot access list '{listName}': {ex.Message}");
                result.IsHealthy = false;
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"List validation error: {ex.Message}");
            result.IsHealthy = false;
        }

        return result;
    }
}
