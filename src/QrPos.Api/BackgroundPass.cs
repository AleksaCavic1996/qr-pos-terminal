using Microsoft.Extensions.Options;

namespace QrPos.Api;

/// <summary>
/// The "background-pass" command: one round of the work the API also does in the background, then exit.
///
/// While the API runs, its own sweeper and dispatcher do this every few seconds. On Azure the API
/// scales to zero when nobody calls it, and then nothing would retry a webhook that failed or expire
/// a forgotten payment. A scheduled job runs this command every few minutes to cover that time.
/// Running next to a live API is safe: expiring is one conditional UPDATE, and the dispatcher claims
/// events with SKIP LOCKED, so two processes never send the same event at once.
/// </summary>
public static class BackgroundPass
{
    /// <summary>Upper bound on dispatch rounds, so a receiver that keeps accepting cannot keep the job alive.</summary>
    private const int MaxDispatchRounds = 10;

    public static async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BackgroundPass));
        var clock = services.GetRequiredService<TimeProvider>();

        var expired = await services.GetRequiredService<PaymentRepository>()
            .ExpireOverdueAsync(clock.GetUtcNow(), cancellationToken);

        var delivered = 0;
        if (!string.IsNullOrEmpty(services.GetRequiredService<IOptions<WebhookOptions>>().Value.Url))
        {
            var dispatcher = services.GetRequiredService<WebhookDispatcher>();
            for (var round = 0; round < MaxDispatchRounds; round++)
            {
                var sent = await dispatcher.DispatchDueAsync(cancellationToken);
                delivered += sent;
                if (sent == 0)
                {
                    break;
                }
            }
        }

        logger.LogInformation("Background pass: {Expired} payment(s) expired, {Delivered} event(s) delivered", expired, delivered);
    }
}
