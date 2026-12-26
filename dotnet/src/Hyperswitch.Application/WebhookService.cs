using Hyperswitch.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Hyperswitch.Application;

/// <param name="Id">The payment or refund. Null if the event needs no action.</param>
public sealed record WebhookTarget(string MerchantId, string? Id, ProcessorEvent Event);

/// <summary>
/// Handles events that a processor sends. An event only says which payment or refund to look at. Its status is then read from the
/// processor, so an event that is repeated, late or out of order cannot do harm.
/// </summary>
public sealed partial class WebhookService(
    IPaymentStore store, IOwnership ownership, IMerchantDirectory merchants, IConnectorGateway connectors, PaymentService payments, RefundService refunds,
    ILogger<WebhookService> logger)
{
    /// <summary>Finds what the event is about, and changes nothing. Throws <see cref="ApiException"/> if that is not something .NET owns.</summary>
    /// <param name="connector">The connector account's id, or the processor's name.</param>
    public async Task<WebhookTarget> FindAsync(string merchantId, string connector, WebhookDelivery delivery, CancellationToken cancellation)
    {
        var account = await merchants.FindWebhookConnectorAsync(merchantId, connector, cancellation);
        var received = await connectors.ReadEventAsync(account, delivery, cancellation);

        var id = received.Subject switch
        {
            EventSubject.Payment => await store.FindPaymentIdAsync(merchantId, account.Id, received.Reference, received.TransactionId, cancellation),
            EventSubject.Refund => await store.FindRefundIdAsync(merchantId, account.Id, received.Reference, received.ConnectorRefundId, cancellation),
            _ => null,
        };
        if (id is not null && await ownership.OwnsAnyAsync(merchantId, [id], cancellation)) return new WebhookTarget(merchantId, id, received);

        // The caller learns nothing about our records without a valid signature.
        if (!received.Verified) throw ApiException.WebhookUnverified();
        // Accepting an unsupported event would make the processor drop something that somebody has to act on.
        if (received.Subject is EventSubject.Unsupported) throw ApiException.NotSupported($"The event {received.Type}");
        if (received.Subject is not EventSubject.None) throw ApiException.WebhookResourceNotFound();
        return new WebhookTarget(merchantId, null, received);
    }

    public async Task ApplyAsync(WebhookTarget target, CancellationToken cancellation)
    {
        var received = target.Event;
        if (!received.Verified) throw ApiException.WebhookUnverified();

        if (target.Id is null) LogIgnored(received.Type, target.MerchantId);
        else if (received.Subject is EventSubject.Payment) await payments.ReconcileAsync(target.MerchantId, target.Id, received.TransactionId, cancellation);
        else await refunds.ReconcileAsync(target.MerchantId, target.Id, received.ConnectorRefundId, cancellation);
    }

    [LoggerMessage(LogLevel.Debug, "Ignored an event of type {Type} for merchant {MerchantId}")]
    private partial void LogIgnored(string type, string merchantId);
}
