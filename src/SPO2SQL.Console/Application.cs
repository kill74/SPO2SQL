using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using SPO2SQL.Configuration;
using SPO2SQL.Logging;
using SPO2SQL.Security;

namespace SPO2SQL;

public sealed class Application : BackgroundService
{
    private readonly ILogger<Application> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SyncExitCode _exitCode;

    private volatile bool _completed;
    private readonly ApplicationOptions _appOptions;
    private readonly SharePointOptions _sharePointOptions;
    private readonly SqlOptions _sqlOptions;

    public Application(
        ILogger<Application> logger,
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime lifetime,
        SyncExitCode exitCode,
        IOptions<ApplicationOptions> appOptions,
        IOptions<SharePointOptions> sharePointOptions,
        IOptions<SqlOptions> sqlOptions)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _lifetime = lifetime;
        _exitCode = exitCode;

        _appOptions = appOptions.Value;
        _sharePointOptions = sharePointOptions.Value;
        _sqlOptions = sqlOptions.Value;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Logger.Configure(_loggerFactory.CreateLogger("SPO2SQL"));

        if (_logger.IsEnabled(LogLevel.Information))
        {
            // Single version source: Directory.Build.props (assembly
            // informational version). The Application:Version option remains
            // as a fallback for unconventional builds.
            string version = typeof(Application).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? _appOptions.Version;
            _logger.LogInformation("═══════════════════════════════════════════════════════════");
            _logger.LogInformation("  {AppName} v{Version}", _appOptions.Name, version);
            _logger.LogInformation("═══════════════════════════════════════════════════════════");
        }

        LogConfigurationSummary();

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // If the host stops us before ExecuteAsync records success (e.g. the
        // shutdown timeout fires during a long CSOM request), the process
        // must not exit 0 for an incomplete synchronization.
        if (!_completed)
        {
            _exitCode.Fail();
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("{AppName} stopping gracefully...", _appOptions.Name);
        }
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.LogInformation("Starting SharePoint to SQL synchronization...");

            SyncSettings settings = BuildSyncSettings();
            ConfigureLegacyBridge(settings);

            if (!settings.HasAppOnlyAuth)
            {
                _logger.LogWarning(
                    "Using legacy username/password authentication. Configure TenantId, ClientId and " +
                    "CertificatePath for app-only authentication, which is required by MFA/Azure AD " +
                    "Conditional Access policies.");
            }
            else
            {
                LogCertificateExpiryWarning(settings);
            }

            // Encryption policy is unconditional — it must not depend on
            // whether connectivity health checks happen to be enabled.
            ValidateSqlEncryption();

            if (_appOptions.EnableHealthChecks)
            {
                await PerformHealthChecksAsync(settings, stoppingToken).ConfigureAwait(false);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Sync configuration: DailyMode={DailyMode}, BatchSize={BatchSize}, Auth={AuthMode}, Metrics={EnableMetrics}",
                    _appOptions.DailyMode,
                    settings.BatchSize,
                    settings.HasAppOnlyAuth ? "app-only" : "username/password",
                    settings.EnableMetrics);
            }

            if (_appOptions.ValidateOnly)
            {
                await ValidateConfiguredListsAsync(settings, stoppingToken).ConfigureAwait(false);
                _completed = true;
                _logger.LogInformation("Validation-only mode completed successfully; no data was synchronized.");
                return;
            }

            await RefreshSQLLists.SPOtoSQLUpdateAsync(
                settings: settings,
                daily: _appOptions.DailyMode,
                cancellationToken: stoppingToken).ConfigureAwait(false);

            _completed = true;
            _logger.LogInformation("SharePoint to SQL synchronization completed successfully");
        }
        catch (SyncPartialFailureException ex)
        {
            _exitCode.Fail(SyncExitCode.PartialFailure);
            _logger.LogError(
                ex,
                "Synchronization partially failed: {Failed} of {Total} list(s) failed. Successful lists are committed; fix the failing list(s) and re-run.",
                ex.FailedLists,
                ex.TotalLists);
        }
        catch (StartupConfigurationException ex)
        {
            _exitCode.Fail(SyncExitCode.ConfigurationFailure);
            _logger.LogError(ex, "Startup configuration is invalid: {Message}", ex.Message);
        }
        catch (HealthCheckFailedException ex)
        {
            _exitCode.Fail(SyncExitCode.HealthCheckFailure);
            _logger.LogError(ex, "Startup health checks failed: {Message}", ex.Message);
        }
        catch (OperationCanceledException)
        {
            _exitCode.Fail();
            _logger.LogWarning("SharePoint to SQL synchronization was cancelled.");
        }
        catch (Exception ex)
        {
            _exitCode.Fail();
            _logger.LogError(ex, "Application failed with error: {Message}", ex.Message);
        }
        finally
        {
            _lifetime.StopApplication();
        }
    }

    private sealed class StartupConfigurationException(string message, Exception? innerException = null)
        : InvalidOperationException(message, innerException);

    private sealed class HealthCheckFailedException(string message)
        : InvalidOperationException(message);

    private void LogConfigurationSummary()
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation("Configuration Summary:");
        _logger.LogInformation("  Environment: {Environment}", _appOptions.Environment);
        _logger.LogInformation("  Metrics Enabled: {EnableMetrics}", _appOptions.EnableMetrics);
        _logger.LogInformation("  Health Checks Enabled: {EnableHealthChecks}", _appOptions.EnableHealthChecks);

        _logger.LogInformation("SharePoint Configuration:");
        _logger.LogInformation("  Site URL: {SiteUrl}", _sharePointOptions.SiteUrl);
        _logger.LogInformation(
            "  Username: {Username}",
            string.IsNullOrEmpty(_sharePointOptions.Username) ? "****** (not configured)" : "******");
        _logger.LogInformation("  Password: ****** (hidden)");
        _logger.LogInformation("  Timeout: {TimeoutSeconds}s", _sharePointOptions.TimeoutSeconds);
        _logger.LogInformation("  Max Retries: {MaxRetries}", _sharePointOptions.MaxRetries);
        _logger.LogInformation("  Initial Retry Delay: {InitialRetryDelayMs}ms", _sharePointOptions.InitialRetryDelayMs);

        _logger.LogInformation("SQL Server Configuration:");
        _logger.LogInformation("  Connection String: {ConnectionString}", MaskConnectionString(_sqlOptions.ConnectionString));
        _logger.LogInformation("  Command Timeout: {CommandTimeoutSeconds}s", _sqlOptions.CommandTimeoutSeconds);
        _logger.LogInformation("  Batch Size: {BatchSize}", _sqlOptions.BatchSize);
        _logger.LogInformation("  Enforce Encryption: {EnforceEncryption}", _sqlOptions.EnforceEncryption);

        _logger.LogInformation("═══════════════════════════════════════════════════════════");
    }

    private SyncSettings BuildSyncSettings() => new()
    {
        Username = _sharePointOptions.Username,
        Password = _sharePointOptions.Password,
        SiteUrl = _sharePointOptions.SiteUrl,
        SqlConnectionString = _sqlOptions.ConnectionString,
        TenantId = _sharePointOptions.TenantId,
        ClientId = _sharePointOptions.ClientId,
        CertificatePath = _sharePointOptions.CertificatePath is string certPath
            ? SharePointOptions.ResolvePath(certPath)
            : null,
        CertificatePassword = _sharePointOptions.CertificatePassword,
        CommandTimeoutSeconds = _sqlOptions.CommandTimeoutSeconds,
        SoftDeleteRetentionDays = _sqlOptions.SoftDeleteRetentionDays,
        AllowEmptyFullSync = _sqlOptions.AllowEmptyFullSync,
        BatchSize = _sqlOptions.BatchSize,
        SharePointPageSize = _sqlOptions.SharePointPageSize ?? _sqlOptions.BatchSize,
        SqlBulkCopyBatchSize = _sqlOptions.SqlBulkCopyBatchSize ?? _sqlOptions.BatchSize,
        MaxRetries = _sharePointOptions.MaxRetries,
        SharePointTimeoutSeconds = _sharePointOptions.TimeoutSeconds,
        InitialRetryDelayMs = _sharePointOptions.InitialRetryDelayMs,
        EnableMetrics = _appOptions.EnableMetrics,
        MaxParallelLists = _appOptions.MaxParallelLists,
        LegacyConfigPath = _appOptions.LegacyConfigPath
    };

    private void ConfigureLegacyBridge(SyncSettings settings)
    {
        CredentialManager.RegisterFallbackProvider(
            new StaticCredentialProvider(
                settings.Username,
                settings.Password,
                settings.SqlConnectionString));
        XmlConfig.ConfigurationReader.SetSharePointBaseUrl(settings.SiteUrl);

        string configPath = settings.LegacyConfigPath ?? "";
        if (!Path.IsPathRooted(configPath))
        {
            configPath = Path.Combine(AppContext.BaseDirectory, configPath);
        }

        // Fail fast: the legacy XML drives every list/column mapping, so a
        // missing or unparsable file is a startup configuration error, not a
        // mid-run surprise.
        if (!File.Exists(configPath))
        {
            throw new StartupConfigurationException(
                $"Legacy configuration file not found at '{configPath}'. " +
                "Set Application:LegacyConfigPath to the deployed UserConfig.xml.");
        }

        XmlConfig.ConfigurationReader.SetConfigPath(configPath);

        Dictionary<string, XmlConfig.ListConfiguration>? configurations;
        try
        {
            configurations = XmlConfig.ConfigurationReader.GetListConfigurations();
        }
        catch (InvalidOperationException ex)
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' could not be parsed: {ex.Message}", ex);
        }

        if (configurations == null || configurations.Count == 0 ||
            configurations.Values.All(list => list.Ignore))
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' defines no active lists.");
        }

        var collisions = configurations.Values
            .Where(list => !list.Ignore)
            .GroupBy(list => SQLInteraction.ToPascalCase(list.Name, false), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(", ", group.Select(list => list.Name)))
            .ToList();
        if (collisions.Count > 0)
        {
            throw new StartupConfigurationException(
                "List names collide after conversion to SQL table names: " +
                $"{string.Join("; ", collisions)}. Rename the lists in the XML configuration.");
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Legacy config loaded from: {ConfigPath} ({ActiveLists} active list(s))",
                configPath,
                configurations.Values.Count(list => !list.Ignore));
        }
    }

    private void LogCertificateExpiryWarning(SyncSettings settings)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                settings.CertificatePath ?? string.Empty,
                string.IsNullOrWhiteSpace(settings.CertificatePassword) ? null : settings.CertificatePassword);

            DateTime expiresUtc = certificate.NotAfter.ToUniversalTime();
            if (expiresUtc < DateTime.UtcNow.AddDays(30))
            {
                _logger.LogWarning(
                    "App-only certificate expires in {DaysRemaining} day(s) on {ExpiryUtc:yyyy-MM-dd}. Rotate it before then.",
                    (int)(expiresUtc - DateTime.UtcNow).TotalDays,
                    expiresUtc);
            }
        }
        catch (Exception ex)
        {
            // Options validation already rejects unloadable certificates; this
            // is a belt-and-braces warning path only.
            _logger.LogWarning(ex, "Could not load app-only certificate to check its expiry.");
        }
    }

    private async Task ValidateConfiguredListsAsync(SyncSettings settings, CancellationToken cancellationToken)
    {
        using var spoUser = SPOUserFactory.Create(settings);
        var checker = new HealthChecker { TimeoutSeconds = settings.SharePointTimeoutSeconds };

        var configurations = XmlConfig.ConfigurationReader.GetListConfigurations() ?? [];
        var failures = new List<string>();

        foreach ((string listName, XmlConfig.ListConfiguration listConfig) in configurations
                     .Where(kvp => !kvp.Value.Ignore))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string listUrl = $"{settings.SiteUrl.TrimEnd('/')}/{listConfig.SharepointList.TrimStart('/')}";

            HealthChecker.HealthCheckResult result = await checker
                .ValidateListAccessAsync(spoUser, listUrl, listName, cancellationToken)
                .ConfigureAwait(false);

            if (result.IsHealthy)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Validation-only: list '{ListName}' is accessible.", listName);
                }
            }
            else
            {
                failures.AddRange(result.Errors.Select(error => $"List '{listName}': {error}"));
            }
        }

        if (failures.Count > 0)
        {
            throw new HealthCheckFailedException(
                "List access validation failed: " + string.Join("; ", failures));
        }
    }

    private async Task PerformHealthChecksAsync(SyncSettings settings, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Performing startup health checks...");

        try
        {
            using var spoUser = SPOUserFactory.Create(settings);
            var checker = new HealthChecker { TimeoutSeconds = settings.SharePointTimeoutSeconds };

            var result = await checker.PerformHealthCheckAsync(
                spoUser,
                settings.SiteUrl,
                settings.SqlConnectionString,
                cancellationToken).ConfigureAwait(false);

            foreach (string warning in result.Warnings)
            {
                _logger.LogWarning("{HealthMessage}", warning);
            }

            foreach (string error in result.Errors)
            {
                _logger.LogError("{HealthMessage}", error);
            }

            if (!result.IsHealthy)
            {
                throw new HealthCheckFailedException(
                    "Startup health checks failed: " + string.Join("; ", result.Errors));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        _logger.LogInformation("Health checks completed");
    }

    private void ValidateSqlEncryption()
    {
        if (!_sqlOptions.EnforceEncryption)
        {
            return;
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(_sqlOptions.ConnectionString);
        }
        catch (ArgumentException ex)
        {
            throw new StartupConfigurationException(
                $"SQL connection string is invalid: {ex.Message}", ex);
        }
        bool encryptionEnabled = builder.ContainsKey("Encrypt") &&
            string.Equals(builder["Encrypt"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase);
        bool trustsServerCertificate = builder.ContainsKey("TrustServerCertificate") &&
            string.Equals(builder["TrustServerCertificate"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase);

        if (!encryptionEnabled || trustsServerCertificate)
        {
            throw new StartupConfigurationException(
                "SQL encryption enforcement requires Encrypt=true and TrustServerCertificate=false.");
        }
    }


    private static string MaskConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return "****** (not configured)";
        }

        var serverMatch = System.Text.RegularExpressions.Regex.Match(
            connectionString,
            @"((?:Server|Data\s*Source|Address|Addr|Network\s*Address)\s*=\s*[^;]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (serverMatch.Success)
        {
            return $"{serverMatch.Groups[1].Value};****** (credentials hidden)";
        }

        return "****** (connection string configured)";
    }
}
