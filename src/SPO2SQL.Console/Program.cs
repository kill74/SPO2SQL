using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using SPO2SQL.Configuration;
using SPO2SQL.Telemetry;

namespace SPO2SQL;

internal sealed class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--setup-secrets", StringComparison.OrdinalIgnoreCase)))
        {
            return CredentialSetup.Run();
        }

        args = NormalizeArgs(args);

        try
        {
            var builder = CreateBuilder(args);
            var host = builder.Build();

            // RunAsync disposes the host when it completes, so resolve the outcome first.
            var exitCode = host.Services.GetRequiredService<SyncExitCode>();

            await host.RunAsync();

            return exitCode.Value;
        }
        catch (OptionsValidationException ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("Configuration validation failed:");
            foreach (var failure in ex.Failures)
            {
                Console.WriteLine($"  - {failure}");
            }
            Console.ResetColor();
            return SyncExitCode.ConfigurationFailure;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Fatal error: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            Console.ResetColor();
            return 1;
        }
    }

    // --validate-only is sugar for the Application:ValidateOnly option, which
    // the configuration binder can then read like any other setting.
    private static string[] NormalizeArgs(string[] args) => args
        .Select(a => string.Equals(a, "--validate-only", StringComparison.OrdinalIgnoreCase)
            ? "--Application:ValidateOnly=true"
            : a)
        .ToArray();

    private static HostApplicationBuilder CreateBuilder(string[] args)
    {
        // Defaults (appsettings, environment, command line) come from
        // CreateApplicationBuilder; layer the remaining sources on top so
        // precedence matches the documented order: JSON < user secrets <
        // environment < SPO2SQL_-prefixed environment < command line.
        var builder = Host.CreateApplicationBuilder(args);

        builder.Configuration.AddUserSecrets<Program>(optional: true);
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddEnvironmentVariables(prefix: "SPO2SQL_");
        builder.Configuration.AddCommandLine(args);

        // Graceful shutdown budget: SharePoint page requests are only
        // cooperatively cancellable, so an in-flight list needs real time to
        // roll back instead of the 5s host default.
        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromSeconds(
                builder.Configuration.GetValue<int?>("Application:ShutdownTimeoutSeconds") ?? 300);
        });

        ConfigureLogging(builder);

        ConfigureTelemetry(builder);

        builder.Services.AddSingleton<SyncExitCode>();
        builder.Services.AddHostedService<Application>();

        builder.Services.AddOptions<ApplicationOptions>()
            .Bind(builder.Configuration.GetSection(ApplicationOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddOptions<SharePointOptions>()
            .Bind(builder.Configuration.GetSection(SharePointOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddOptions<SqlOptions>()
            .Bind(builder.Configuration.GetSection(SqlOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        return builder;
    }

    private static void ConfigureLogging(HostApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();

        // JSON for log shippers/aggregators; plain text otherwise. The Debug
        // provider is intentionally not registered: it only writes to an
        // attached debugger and adds noise in service hosts.
        if (builder.Configuration.GetValue<bool>("Application:JsonConsoleLogging"))
        {
            builder.Logging.AddJsonConsole();
        }
        else
        {
            builder.Logging.AddConsole();
        }

        var appOptions = builder.Configuration
            .GetSection(ApplicationOptions.SectionName)
            .Get<ApplicationOptions>();
        if (appOptions != null)
        {
            builder.Logging.SetMinimumLevel(appOptions.LogLevel);
        }
    }

    private static void ConfigureTelemetry(HostApplicationBuilder builder)
    {
        if (!builder.Configuration.GetValue<bool>("Application:EnableMetrics", true))
        {
            return;
        }

        bool useOtlp = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));

        // Console export is for local development only; without an OTLP
        // endpoint (or the explicit opt-in) telemetry is collected in-process
        // but not written to stdout, which belongs to logs.
        bool useConsole = !useOtlp &&
            builder.Configuration.GetValue<bool>("Application:EnableConsoleTelemetry");

        var telemetry = builder.Services.AddOpenTelemetry();

        telemetry.WithMetrics(metrics =>
        {
            metrics.AddMeter(SyncMetrics.MeterName);

            if (useOtlp)
            {
                metrics.AddOtlpExporter();
            }
            else if (useConsole)
            {
                metrics.AddConsoleExporter();
            }
        });

        telemetry.WithTracing(tracing =>
        {
            tracing.AddSource(SyncTracing.SourceName);

            if (useOtlp)
            {
                tracing.AddOtlpExporter();
            }
            else if (useConsole)
            {
                tracing.AddConsoleExporter();
            }
        });
    }
}
