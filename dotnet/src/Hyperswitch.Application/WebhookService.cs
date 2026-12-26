using Hyperswitch.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Hyperswitch.Application;

/// <summary>
/// Handles events that a processor sends. An event only says which payment or refund to look at. Its status is then read from the
/// processor, so an event that is repeated, late or out of order cannot do harm.
/// </summary>
public sealed partial class WebhookService(
    IPaymentStore store, IMerchantDirectory merchants, IConnectorGateway connectors, PaymentService payments, RefundService refunds,
    ILogger<WebhookService> logger)
{
    /// <param name="connector">The connector account's id, or the processor's name.</param>
    public async Task HandleAsync(string merchantId, string connector, WebhookDelivery delivery, CancellationToken cancellation)
    {
        var account = await merchants.FindWebhookConnectorAsync(merchantId, connector, cancellation);
        var received = await connectors.ReadEventAsync(account, delivery, cancellation);

        switch (received.Subject)
        {
            case EventSubject.Payment:
                var paymentId = await store.FindPaymentIdAsync(merchantId, account.Id, received.Reference, received.TransactionId, cancellation)
                    ?? throw ApiException.WebhookResourceNotFound();
                await payments.ReconcileAsync(merchantId, paymentId, received.TransactionId, cancellation);
                break;

            case EventSubject.Refund:
                var refundId = await store.FindRefundIdAsync(merchantId, account.Id, received.Reference, received.ConnectorRefundId, cancellation)
                    ?? throw ApiException.WebhookResourceNotFound();
                await refunds.ReconcileAsync(merchantId, refundId, received.ConnectorRefundId, cancellation);
                break;

            case EventSubject.Unsupported:
                // Accepting it would make the processor drop an event that somebody has to act on.
                throw ApiException.NotSupported($"The event {received.Type}");

            case EventSubject.None:
                LogIgnored(received.Type, account.Id);
                break;
        }
    }

    [LoggerMessage(LogLevel.Debug, "Ignored an event of type {Type} for connector account {ConnectorAccountId}")]
    private partial void LogIgnored(string type, string connectorAccountId);
}
