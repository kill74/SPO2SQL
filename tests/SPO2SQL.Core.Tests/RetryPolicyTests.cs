using FluentAssertions;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class RetryPolicyTests
{
    [Fact]
    public void ExecuteWithRetry_SuccessfulOperation_ReturnsResult()
    {
        var policy = new RetryPolicy(maxRetries: 2, initialDelayMs: 100);

        var result = policy.ExecuteWithRetry(() => 42);

        result.Should().Be(42);
    }

    [Fact]
    public void ExecuteWithRetry_FailsAllAttempts_ThrowsLastException()
    {
        var policy = new RetryPolicy(maxRetries: 2, initialDelayMs: 100);
        var attempts = 0;

        var act = () => policy.ExecuteWithRetry(() =>
        {
            attempts++;
            throw new TimeoutException("Simulated transient error");
        });

        act.Should().Throw<InvalidOperationException>()
           .WithMessage("Operation 'Unknown' failed after 3 attempts.")
           .Which.InnerException.Should().BeOfType<TimeoutException>()
           .Which.Message.Should().Be("Simulated transient error");
        attempts.Should().Be(3);
    }

    [Fact]
    public void ExecuteWithRetry_SucceedsOnRetry_ReturnsResult()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        var attempts = 0;

        var result = policy.ExecuteWithRetry(() =>
        {
            attempts++;
            if (attempts < 2)
            {
                throw new TimeoutException("Simulated transient error");
            }

            return 99;
        });

        result.Should().Be(99);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_SucceedsOnRetry_ReturnsResult()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        var attempts = 0;

        var result = await policy.ExecuteWithRetryAsync(async () =>
        {
            attempts++;
            await Task.Yield();
            if (attempts < 3)
            {
                throw new TimeoutException("Simulated transient error");
            }

            return 42;
        }, CancellationToken.None);

        result.Should().Be(42);
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool invoked = false;

        var act = async () => await policy.ExecuteWithRetryAsync(
            () =>
            {
                invoked = true;
                return Task.FromResult(1);
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        invoked.Should().BeFalse();
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    [InlineData(System.Net.HttpStatusCode.RequestTimeout)]
    [InlineData(System.Net.HttpStatusCode.GatewayTimeout)]
    public void IsTransientError_WithTransientHttpStatus_ReturnsTrue(System.Net.HttpStatusCode status)
    {
        var result = RetryPolicy.IsTransientError(new HttpRequestException("transient", null, status));

        result.Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithBadRequest_ReturnsFalse()
    {
        var result = RetryPolicy.IsTransientError(
            new HttpRequestException("bad", null, System.Net.HttpStatusCode.BadRequest));

        result.Should().BeFalse();
    }

    [Fact]
    public void IsTransientError_WithRetryExhausted_ReturnsFalse()
    {
        // Already-retried failures must not be retried again by outer layers.
        var ex = new RetryExhaustedException("failed after attempts", new TimeoutException());
        RetryPolicy.IsTransientError(ex).Should().BeFalse();
    }

    [Theory]
    [InlineData(System.Net.WebExceptionStatus.ConnectFailure)]
    [InlineData(System.Net.WebExceptionStatus.NameResolutionFailure)]
    [InlineData(System.Net.WebExceptionStatus.ReceiveFailure)]
    [InlineData(System.Net.WebExceptionStatus.Timeout)]
    public void IsTransientError_WithNoResponseWebException_ReturnsTrue(System.Net.WebExceptionStatus status)
    {
        var ex = new System.Net.WebException("network down", status);

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithSocketInnerHttpException_ReturnsTrue()
    {
        var ex = new HttpRequestException(
            "dns failed", new System.Net.Sockets.SocketException());

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithTaskCanceledWrappingTimeout_ReturnsTrue()
    {
        var ex = new TaskCanceledException("timed out", new TimeoutException());

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithTimeoutException_ReturnsTrue()
    {
        var result = RetryPolicy.IsTransientError(new TimeoutException());

        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(1205)]
    [InlineData(-2)]
    [InlineData(40501)]
    [InlineData(49918)]
    [InlineData(10054)]
    public void IsTransientSqlErrorNumber_TransientNumbers_ReturnsTrue(int number)
    {
        RetryPolicy.IsTransientSqlErrorNumber(number).Should().BeTrue();
    }

    [Theory]
    [InlineData(2628)]
    [InlineData(8152)]
    [InlineData(207)]
    [InlineData(547)]
    public void IsTransientSqlErrorNumber_DataErrors_ReturnsFalse(int number)
    {
        RetryPolicy.IsTransientSqlErrorNumber(number).Should().BeFalse();
    }

    [Theory]
    [InlineData("120", 120)]
    [InlineData(" 30 ", 30)]
    [InlineData("0", 0)]
    public void ParseRetryAfter_WithDeltaSeconds_ReturnsDelay(string header, int expectedSeconds)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        RetryPolicy.ParseRetryAfter(header, now)
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void ParseRetryAfter_WithHttpDate_ReturnsDelayFromNow()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        string header = now.AddSeconds(90).ToString("r", System.Globalization.CultureInfo.InvariantCulture);

        RetryPolicy.ParseRetryAfter(header, now)
            .Should().Be(TimeSpan.FromSeconds(90));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("not-a-date")]
    public void ParseRetryAfter_WithInvalidValues_ReturnsNull(string? header)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        RetryPolicy.ParseRetryAfter(header, now).Should().BeNull();
    }

    [Fact]
    public void ParseRetryAfter_WithPastHttpDate_ReturnsNull()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        string header = now.AddSeconds(-90).ToString("r", System.Globalization.CultureInfo.InvariantCulture);

        RetryPolicy.ParseRetryAfter(header, now).Should().BeNull();
    }

    [Fact]
    public void IsTransientError_WithNull_ReturnsFalse()
    {
        var result = RetryPolicy.IsTransientError(null!);

        result.Should().BeFalse();
    }

    [Fact]
    public void Constructor_WithInvalidMaxRetries_ThrowsArgumentException()
    {
        var act = () => new RetryPolicy(maxRetries: 0);

        act.Should().Throw<ArgumentException>()
           .WithParameterName("maxRetries");
    }

    [Fact]
    public void Constructor_WithInvalidDelay_ThrowsArgumentException()
    {
        var act = () => new RetryPolicy(maxRetries: 3, initialDelayMs: 50);

        act.Should().Throw<ArgumentException>()
           .WithParameterName("initialDelayMs");
    }

    [Fact]
    public void ExecuteWithRetry_WithCancellation_ThrowsOperationCanceledException()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool invoked = false;

        var act = () => policy.ExecuteWithRetry(() =>
        {
            invoked = true;
            return 42;
        }, cts.Token);

        act.Should().Throw<OperationCanceledException>();
        invoked.Should().BeFalse();
    }

    [Fact]
    public void ExecuteWithRetry_NonTransientError_IsNotRetried()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        int attempts = 0;

        var act = () => policy.ExecuteWithRetry<int>(() =>
        {
            attempts++;
            throw new InvalidOperationException("deterministic failure");
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("deterministic failure");
        attempts.Should().Be(1);
    }

    [Fact]
    public void ExecuteWithRetry_RetryExhaustedFromInnerPolicy_IsNotRetriedAgain()
    {
        // Outer layers must not multiply attempts when a nested policy is
        // already exhausted.
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        int attempts = 0;
        var exhausted = new RetryExhaustedException("inner policy exhausted", new TimeoutException());

        var act = () => policy.ExecuteWithRetry<int>(() =>
        {
            attempts++;
            throw exhausted;
        });

        act.Should().Throw<RetryExhaustedException>().Which.Should().BeSameAs(exhausted);
        attempts.Should().Be(1);
    }

    [Fact]
    public void ExecuteWithRetry_ActionOverload_RetriesTransientFailure()
    {
        var policy = new RetryPolicy(maxRetries: 2, initialDelayMs: 100);
        int attempts = 0;

        policy.ExecuteWithRetry(() =>
        {
            attempts++;
            if (attempts < 2)
            {
                throw new TimeoutException("Simulated transient error");
            }
        });

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_NonGenericOverload_RetriesTransientFailure()
    {
        var policy = new RetryPolicy(maxRetries: 2, initialDelayMs: 100);
        int attempts = 0;

        await policy.ExecuteWithRetryAsync(async () =>
        {
            attempts++;
            await Task.Yield();
            if (attempts < 2)
            {
                throw new TimeoutException("Simulated transient error");
            }
        }, CancellationToken.None);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_CancelledDuringRetryDelay_ThrowsOperationCanceledException()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 10_000);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = async () => await policy.ExecuteWithRetryAsync<int>(
            () => throw new TimeoutException("Simulated transient error"),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ExecuteWithRetry_CancelledDuringRetryDelay_ThrowsOperationCanceledException()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 10_000);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => policy.ExecuteWithRetry<int>(
            () => throw new TimeoutException("Simulated transient error"),
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [Theory]
    [InlineData(1, 1000, 900, 1100)]
    [InlineData(2, 1000, 1800, 2200)]
    [InlineData(3, 1000, 3600, 4400)]
    [InlineData(4, 1000, 7200, 8800)]
    public void CalculateBackoffDelay_AppliesExponentialBackoffWithTenPercentJitter(
        int attempt, int initialDelayMs, int minimum, int maximum)
    {
        int delay = RetryPolicy.CalculateBackoffDelay(attempt, initialDelayMs);

        delay.Should().BeInRange(minimum, maximum);
    }

    [Fact]
    public void CalculateBackoffDelay_NeverGoesBelowMinimumDelay()
    {
        RetryPolicy.CalculateBackoffDelay(attempt: 1, initialDelayMs: 100)
            .Should().BeGreaterThanOrEqualTo(100);
    }

    [Fact]
    public void CalculateDelay_WithRetryAfterHeader_UsesServerDelay()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 1000);

        int delay = policy.CalculateDelay(attempt: 1, ThrottledWithRetryAfter("120"), honorRetryAfter: true);

        delay.Should().Be(120_000);
    }

    [Fact]
    public void CalculateDelay_WithRetryAfterHeader_CapsAtFiveMinutes()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 1000);

        int delay = policy.CalculateDelay(attempt: 1, ThrottledWithRetryAfter("600"), honorRetryAfter: true);

        delay.Should().Be(300_000);
    }

    [Fact]
    public void CalculateDelay_WithoutRetryAfterHonouring_UsesBackoff()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 1000);

        int delay = policy.CalculateDelay(attempt: 1, ThrottledWithRetryAfter("120"), honorRetryAfter: false);

        delay.Should().BeInRange(900, 1100);
    }

    private static System.Net.WebException ThrottledWithRetryAfter(string headerValue)
    {
        var response = new StubWebResponse(
            new System.Net.WebHeaderCollection { { "Retry-After", headerValue } });

        return new System.Net.WebException(
            "throttled", null, System.Net.WebExceptionStatus.ProtocolError, response);
    }

    private sealed class StubWebResponse(System.Net.WebHeaderCollection headers) : System.Net.WebResponse
    {
        public override System.Net.WebHeaderCollection Headers => headers;

        public override System.IO.Stream GetResponseStream() => System.IO.Stream.Null;
    }
}
