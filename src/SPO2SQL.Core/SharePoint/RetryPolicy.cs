using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SharePoint.Client;
using Polly;
using Polly.Retry;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

/// <summary>
/// Raised when a <see cref="RetryPolicy"/> exhausts its attempts. Distinct so
/// outer retry layers can tell "already retried to exhaustion" apart from a
/// fresh transient failure instead of multiplying attempts (4x4=16) across
/// nested policies.
/// </summary>
internal sealed class RetryExhaustedException(string message, Exception? innerException)
    : InvalidOperationException(message, innerException);

/// <summary>
/// Retry facade backed by a Polly resilience pipeline. The pipeline owns the
/// retry orchestration (attempt counting, exception filtering, backoff and
/// cancellation) while this type keeps SPO2SQL's historical configuration
/// contract, transient-error classification, logging and exhaustion exception.
/// </summary>
public class RetryPolicy
{
    /// <summary>SharePoint throttling never asks us to wait longer than this.</summary>
    private const int MaxRetryAfterDelayMs = 300_000;

    private readonly int _maxRetries;
    private readonly int _initialDelayMs;
    private readonly ResiliencePipeline _syncPipeline;
    private readonly ResiliencePipeline _asyncPipeline;

    public RetryPolicy(int maxRetries = 3, int initialDelayMs = 1000)
    {
        if (maxRetries < 1)
        {
            throw new ArgumentException("Maximum retries must be at least 1.", nameof(maxRetries));
        }

        if (initialDelayMs < 100)
        {
            throw new ArgumentException("Initial delay must be at least 100ms.", nameof(initialDelayMs));
        }

        _maxRetries = maxRetries;
        _initialDelayMs = initialDelayMs;

        // Only the asynchronous pipeline honours a server-provided Retry-After,
        // matching the in-house implementation where just the async overload
        // inspected WebException response headers.
        _syncPipeline = BuildPipeline(honorRetryAfter: false);
        _asyncPipeline = BuildPipeline(honorRetryAfter: true);
    }

    private ResiliencePipeline BuildPipeline(bool honorRetryAfter) =>
        new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = args => new ValueTask<bool>(IsTransientError(args.Outcome.Exception!)),
                MaxRetryAttempts = _maxRetries,
                Delay = TimeSpan.FromMilliseconds(_initialDelayMs),
                BackoffType = DelayBackoffType.Exponential,
                DelayGenerator = args => new ValueTask<TimeSpan?>(
                    TimeSpan.FromMilliseconds(
                        CalculateDelay(args.AttemptNumber + 1, args.Outcome.Exception, honorRetryAfter))),
                OnRetry = args =>
                {
                    string operationName = args.Context.OperationKey ?? "Unknown";
                    Logger.LogWarning(
                        $"Transient error in '{operationName}': {args.Outcome.Exception?.Message}. " +
                        $"Retrying in {(int)args.RetryDelay.TotalMilliseconds}ms (attempt {args.AttemptNumber + 1}/{_maxRetries})");
                    return default;
                },
            })
            .Build();

    public T ExecuteWithRetry<T>(Func<T> operation, string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        return Execute(_syncPipeline, operationName, _ => operation(), CancellationToken.None);
    }

    public T ExecuteWithRetry<T>(Func<T> operation, CancellationToken cancellationToken, string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        return Execute(_syncPipeline, operationName, _ => operation(), cancellationToken);
    }

    /// <summary>
    /// Async variant used by the synchronization pipeline. Delays are cancellation-aware.
    /// </summary>
    public async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken,
        string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        return await ExecuteAsync(
            _asyncPipeline,
            operationName,
            _ => operation(),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ExecuteWithRetryAsync(
        Func<Task> operation,
        CancellationToken cancellationToken,
        string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        await ExecuteAsync(
            _asyncPipeline,
            operationName,
            async _ =>
            {
                await operation().ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public void ExecuteWithRetry(Action operation, CancellationToken cancellationToken, string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        Execute(_syncPipeline, operationName, _ =>
        {
            operation();
            return true;
        }, cancellationToken);
    }

    public void ExecuteWithRetry(Action operation, string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        Execute(_syncPipeline, operationName, _ =>
        {
            operation();
            return true;
        }, CancellationToken.None);
    }

    private T Execute<T>(
        ResiliencePipeline pipeline,
        string operationName,
        Func<CancellationToken, T> operation,
        CancellationToken cancellationToken)
    {
        // The in-house loop checked the token before every attempt, including
        // the first one, so a pre-cancelled token never ran the operation.
        cancellationToken.ThrowIfCancellationRequested();

        ResilienceContext context = ResilienceContextPool.Shared.Get(operationName, cancellationToken);
        int attempt = 0;

        try
        {
            return pipeline.Execute(
                ctx =>
                {
                    if (attempt > 0)
                    {
                        Logger.LogWarning(
                            $"Retry attempt {attempt} of {_maxRetries} for operation '{operationName}'");
                    }

                    attempt++;
                    return operation(ctx.CancellationToken);
                },
                context);
        }
        catch (Exception ex) when (IsTransientError(ex))
        {
            // Cancellation wins over the retry outcome, like the loop that
            // observed the token at the start of the next attempt.
            cancellationToken.ThrowIfCancellationRequested();

            throw new RetryExhaustedException(
                $"Operation '{operationName}' failed after {_maxRetries + 1} attempts.", ex);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private async Task<T> ExecuteAsync<T>(
        ResiliencePipeline pipeline,
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ResilienceContext context = ResilienceContextPool.Shared.Get(operationName, cancellationToken);
        int attempt = 0;

        try
        {
            return await pipeline.ExecuteAsync(
                async ctx =>
                {
                    if (attempt > 0)
                    {
                        Logger.LogWarning(
                            $"Retry attempt {attempt} of {_maxRetries} for operation '{operationName}'");
                    }

                    attempt++;
                    return await operation(ctx.CancellationToken).ConfigureAwait(false);
                },
                context).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransientError(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();

            throw new RetryExhaustedException(
                $"Operation '{operationName}' failed after {_maxRetries + 1} attempts.", ex);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>
    /// SQL Server / Azure SQL error numbers that are safe to retry: deadlock
    /// victim (1205), command timeout (-2), Azure transient faults and
    /// network errors. Data errors (truncation, constraint violations,
    /// syntax) are deliberately excluded.
    /// </summary>
    internal static bool IsTransientSqlErrorNumber(int number) => number is
        1205 or -2 or
        40501 or 40613 or 40197 or 10928 or 10929 or
        49918 or 49919 or 49920 or
        10053 or 10054 or 10060;

    public static bool IsTransientError(Exception ex)
    {
        if (ex == null)
        {
            return false;
        }

        if (ex is RetryExhaustedException)
        {
            return false;
        }

        if (ex is SqlException sqlEx)
        {
            return sqlEx.Errors.Cast<SqlError>().Any(error => IsTransientSqlErrorNumber(error.Number));
        }

        // Plain HTTP clients (e.g. the Graph spike reader): throttling and
        // gateway statuses are transient by definition. GetRetryAfterDelay
        // only reads WebException headers, so RetryPolicy callers using
        // HttpClient rely on the exponential backoff here.
        if (ex is HttpRequestException httpEx &&
            (httpEx.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.RequestTimeout
                or HttpStatusCode.GatewayTimeout ||
             httpEx.StatusCode == null && HasSocketOrIoInner(httpEx)))
        {
            return true;
        }

        if (ex is ServerException serverEx)
        {
            // Deterministic server codes (access denied, version conflict) are
            // deliberately not transient: retrying with the same cached token
            // and context cannot succeed.
            return serverEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                   serverEx.Message.Contains("throttl", StringComparison.OrdinalIgnoreCase) ||
                   serverEx.Message.Contains("service unavailable", StringComparison.OrdinalIgnoreCase);
        }

        if (ex is WebException outerWebEx)
        {
            if (IsWebExceptionTransient(outerWebEx))
            {
                return true;
            }
        }

        if (ex.InnerException is WebException webEx)
        {
            var response = webEx.Response as HttpWebResponse;
            if (response != null)
            {
                return response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                       response.StatusCode == HttpStatusCode.GatewayTimeout ||
                       response.StatusCode == HttpStatusCode.RequestTimeout ||
                       (int)response.StatusCode == 429;
            }
        }

        if (ex is TimeoutException)
        {
            return true;
        }

        if (ex.InnerException != null)
        {
            return IsTransientError(ex.InnerException);
        }

        return false;
    }

    private static bool IsWebExceptionTransient(WebException webEx)
    {
        var response = webEx.Response as HttpWebResponse;
        if (response != null)
        {
            return response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                   response.StatusCode == HttpStatusCode.GatewayTimeout ||
                   response.StatusCode == HttpStatusCode.RequestTimeout ||
                   (int)response.StatusCode == 429;
        }

        // No response at all: DNS/connect/reset/timeout style failures are the
        // classic transients (TLS/trust failures are deliberately excluded).
        return webEx.Status is WebExceptionStatus.Timeout
            or WebExceptionStatus.ConnectFailure
            or WebExceptionStatus.NameResolutionFailure
            or WebExceptionStatus.ReceiveFailure
            or WebExceptionStatus.ConnectionClosed;
    }

    private static bool HasSocketOrIoInner(Exception ex)
    {
        for (Exception? current = ex.InnerException; current != null; current = current.InnerException)
        {
            if (current is SocketException or IOException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses a Retry-After header value (delta-seconds or HTTP-date) into a
    /// delay relative to <paramref name="now"/>. Returns null when the value
    /// is missing, malformed, negative, or already in the past.
    /// </summary>
    internal static TimeSpan? ParseRetryAfter(string? headerValue, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        string value = headerValue.Trim();

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds))
        {
            return seconds >= 0 ? TimeSpan.FromSeconds(seconds) : null;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset retryAt))
        {
            TimeSpan delay = retryAt - now;
            return delay > TimeSpan.Zero ? delay : null;
        }

        return null;
    }

    internal int CalculateDelay(int attempt, Exception? exception, bool honorRetryAfter)
    {
        TimeSpan? retryAfter = honorRetryAfter ? GetRetryAfterDelay(exception) : null;

        return (int)Math.Min(
            retryAfter?.TotalMilliseconds ?? CalculateBackoffDelay(attempt, _initialDelayMs),
            MaxRetryAfterDelayMs);
    }

    private static TimeSpan? GetRetryAfterDelay(Exception? ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is WebException webException &&
                webException.Response?.Headers["Retry-After"] is string header)
            {
                return ParseRetryAfter(header, DateTimeOffset.UtcNow);
            }
        }

        return null;
    }

    internal static int CalculateBackoffDelay(int attempt, int initialDelayMs)
    {
        int exponentialDelay = initialDelayMs * (int)Math.Pow(2, attempt - 1);

        int jitter = (int)(exponentialDelay * 0.1 * (Random.Shared.NextDouble() - 0.5) * 2);

        return Math.Max(100, exponentialDelay + jitter);
    }

    public override string ToString()
    {
        return $"RetryPolicy [MaxRetries: {_maxRetries}, InitialDelay: {_initialDelayMs}ms, " +
               $"MaxBackoff: {CalculateBackoffDelay(_maxRetries, _initialDelayMs)}ms]";
    }
}
