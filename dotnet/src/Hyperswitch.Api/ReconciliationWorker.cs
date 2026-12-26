using Hyperswitch.Application;

namespace Hyperswitch.Api;

public sealed partial class ReconciliationWorker(ReconciliationService reconciliation, TimeProvider clock, ILogger<ReconciliationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        while (await timer.WaitForNextTickAsync(stopping))
        {
            try
            {
                await reconciliation.RunAsync(stopping);
            }
            catch (Exception exception) when (!stopping.IsCancellationRequested)
            {
                // Without this, one lost database connection would stop the whole service.
                LogFailed(exception);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "The check of unsettled payments failed. It runs again shortly")]
    private partial void LogFailed(Exception exception);
}
