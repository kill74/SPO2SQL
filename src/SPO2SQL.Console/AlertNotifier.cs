using System.Text.Json;

namespace SPO2SQL;

/// <summary>
/// Best-effort failure notification: POSTs a small JSON payload to a configured
/// webhook (Teams/Slack/PagerDuty/generic) when a run ends non-zero. Alerting
/// must never mask the sync outcome, so every failure inside the notifier is
/// logged and swallowed. Payloads contain only the app name, exit code, the
/// (truncated) error message and a timestamp — never credentials or connection
/// strings.
/// </summary>
public sealed class AlertNotifier
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _httpClient;
    private readonly string? _webhookUrl;
    private readonly ILogger<AlertNotifier> _logger;

    public AlertNotifier(HttpClient httpClient, string? webhookUrl, ILogger<AlertNotifier> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClient = httpClient;
        _webhookUrl = string.IsNullOrWhiteSpace(webhookUrl) ? null : webhookUrl.Trim();
        _logger = logger;
    }

    public bool IsConfigured => _webhookUrl != null;

    /// <summary>Builds the JSON payload posted to the webhook (secrets-free by construction).</summary>
    public static string BuildPayloadJson(int exitCode, string appName, string message, DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(appName);
        ArgumentNullException.ThrowIfNull(message);

        string trimmed = message.Length > 2000 ? message[..2000] : message;
        return JsonSerializer.Serialize(new
        {
            app = appName,
            exitCode,
            message = trimmed,
            timestampUtc = utcNow.ToString("O")
        });
    }

    /// <summary>Posts a failure alert. Never throws.</summary>
    public async Task NotifyFailureAsync(
        int exitCode, string appName, string message, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return;
        }

        try
        {
            string json = BuildPayloadJson(exitCode, appName, message, DateTimeOffset.UtcNow);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(s_timeout);
            using HttpResponseMessage response =
                await _httpClient.PostAsync(_webhookUrl, content, timeout.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failure-alert webhook returned {StatusCode} (exit code {ExitCode} was not acknowledged).",
                    (int)response.StatusCode, exitCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure-alert webhook notification failed (exit code {ExitCode}).", exitCode);
        }
    }
}
