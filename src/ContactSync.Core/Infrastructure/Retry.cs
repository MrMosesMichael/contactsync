using Microsoft.Extensions.Logging;

namespace ContactSync.Core.Infrastructure;

/// <summary>Exponential backoff with jitter for transient API failures (429, 5xx, network blips).</summary>
public static class Retry
{
    /// <param name="classify">Returns null if the exception isn't transient; otherwise an optional server-provided delay (e.g. Retry-After), or TimeSpan.Zero to use backoff.</param>
    public static async Task<T> RunAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> action,
        Func<Exception, TimeSpan?> classify,
        ILogger logger,
        CancellationToken ct,
        int maxAttempts = 6,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && !ct.IsCancellationRequested && classify(ex) is { } hint)
            {
                var backoff = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)) + Random.Shared.NextDouble());
                var wait = hint > TimeSpan.Zero ? hint : backoff;
                logger.LogWarning("{Operation} failed (attempt {Attempt}/{Max}): {Error}. Retrying in {Delay:0.0}s",
                    operation, attempt, maxAttempts, ex.Message, wait.TotalSeconds);
                await delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    public static Task RunAsync(
        string operation,
        Func<CancellationToken, Task> action,
        Func<Exception, TimeSpan?> classify,
        ILogger logger,
        CancellationToken ct,
        int maxAttempts = 6,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        RunAsync<bool>(operation, async c => { await action(c).ConfigureAwait(false); return true; }, classify, logger, ct, maxAttempts, delay);

    /// <summary>Treats network-level failures as transient.</summary>
    public static bool IsNetworkError(Exception ex) =>
        ex is HttpRequestException or TimeoutException or IOException
        || (ex is TaskCanceledException && ex.InnerException is TimeoutException);
}
