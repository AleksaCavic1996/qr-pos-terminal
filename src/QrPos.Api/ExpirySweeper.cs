using Microsoft.Extensions.Options;

namespace QrPos.Api;

/// <summary>
/// Writes "Expired" to payments nobody paid in time. Correctness does not depend on it: every read and
/// every state change compares the deadline itself. The sweep only keeps the stored status tidy, so
/// reports and the one-pending-payment-per-terminal index see the truth.
/// </summary>
public sealed class ExpirySweeper(
    PaymentRepository repository,
    IOptions<PaymentOptions> options,
    TimeProvider clock,
    ILogger<ExpirySweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.SweepIntervalSeconds;
        if (seconds <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var expired = await repository.ExpireOverdueAsync(clock.GetUtcNow(), stoppingToken);
                if (expired > 0)
                {
                    logger.LogInformation("Marked {Count} overdue payment(s) as expired", expired);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The database may be briefly unavailable; the next tick tries again.
                logger.LogWarning(ex, "Expiry sweep failed");
            }
        }
    }
}
