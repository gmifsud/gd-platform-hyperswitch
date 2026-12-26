using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Microsoft.Extensions.Logging;

namespace Hyperswitch.Application;

/// <summary>Asks the processor about payments and refunds that are still unsettled, in case no webhook arrives.</summary>
public sealed partial class ReconciliationService(IPaymentStore store, PaymentService payments, RefundService refunds, ILogger<ReconciliationService> logger)
{
    private const int BatchSize = 50;

    /// <summary>Checks everything that is due. Safe to run on several instances at once, because each one claims what it checks.</summary>
    public async Task RunAsync(CancellationToken cancellation)
    {
        IReadOnlyList<(string MerchantId, string PaymentId)> due;
        do
        {
            due = await store.ClaimDueChecksAsync(BatchSize, cancellation);
            foreach (var (merchantId, paymentId) in due)
            {
                try
                {
                    await CheckAsync(merchantId, paymentId, cancellation);
                }
                catch (Exception exception) when (!cancellation.IsCancellationRequested)
                {
                    LogFailed(exception, paymentId);
                }
            }
        }
        while (due.Count == BatchSize);
    }

    private async Task CheckAsync(string merchantId, string paymentId, CancellationToken cancellation)
    {
        var payment = await payments.ReconcileAsync(merchantId, paymentId, transactionId: null, cancellation);
        foreach (var refund in payment.Refunds.Where(refund => refund.Status == RefundStatus.Pending))
            await refunds.ReconcileAsync(merchantId, refund.RefundId, connectorRefundId: null, cancellation);
        await store.StopCheckingIfSettledAsync(merchantId, paymentId, cancellation);
    }

    [LoggerMessage(LogLevel.Error, "Could not check payment {PaymentId}. It will be tried again")]
    private partial void LogFailed(Exception exception, string paymentId);
}
