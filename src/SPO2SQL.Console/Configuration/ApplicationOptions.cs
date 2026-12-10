using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;

namespace SPO2SQL.Configuration;

public record ApplicationOptions
{
    public const string SectionName = "Application";

    [Required]
    public string Name { get; init; } = "SharePoint Sync Tool";

    [Required]
    public string Version { get; init; } = "2.1.0";

    [EnumDataType(typeof(LogLevel), ErrorMessage = "LogLevel must be a defined log level.")]
    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    public bool EnableMetrics { get; init; } = true;

    /// <summary>
    /// Export telemetry to the console. Intended for local development only;
    /// in production leave this off and set OTEL_EXPORTER_OTLP_ENDPOINT (or
    /// disable metrics) so stdout stays reserved for logs.
    /// </summary>
    public bool EnableConsoleTelemetry { get; init; }

    /// <summary>Publish distributed traces (independent of metrics).</summary>
    public bool EnableTracing { get; init; } = true;

    /// <summary>Emit logs as single-line JSON (for log shippers/aggregators) instead of text.</summary>
    public bool JsonConsoleLogging { get; init; }

    /// <summary>
    /// Graceful shutdown budget. SharePoint page requests are only cooperatively
    /// cancellable, so the default host timeout (5s) is too small to roll back
    /// an in-flight list cleanly.
    /// </summary>
    [Range(5, 3600, ErrorMessage = "Shutdown timeout must be between 5 and 3600 seconds")]
    public int ShutdownTimeoutSeconds { get; init; } = 300;

    public bool EnableHealthChecks { get; init; } = true;

    public string Environment { get; init; } = "Production";

    public bool DailyMode { get; init; } = true;

    /// <summary>
    /// When true, validate configuration, legacy XML, health checks and list
    /// access, then exit without synchronizing any data. Set with the
    /// <c>--validate-only</c> command-line flag.
    /// </summary>
    public bool ValidateOnly { get; init; }

    /// <summary>Number of lists that may be synchronized concurrently.</summary>
    [Range(1, 16, ErrorMessage = "MaxParallelLists must be between 1 and 16")]
    public int MaxParallelLists { get; init; } = 8;

    [Required]
    public string LegacyConfigPath { get; init; } = "XmlConfig/UserConfig.xml";
}
