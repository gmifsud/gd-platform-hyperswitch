using Hyperswitch.Domain;

namespace Hyperswitch.Application.Ports;

public interface IPaymentStore
{
    /// <summary>Saves the payment and records .NET as its owner. Throws <see cref="ApiException"/> if the id is taken.</summary>
    Task CreateAsync(Payment payment, CancellationToken cancellation);

    /// <summary>Finds a payment that .NET owns. Payments owned by the Rust router are reported as such, never returned.</summary>
    Task<Payment?> FindAsync(string merchantId, string paymentId, CancellationToken cancellation);

    /// <summary>
    /// Compare-and-set: writes <paramref name="next"/> only if both statuses are still those of <paramref name="current"/>.
    /// Returns false when another request changed the payment first.
    /// </summary>
    /// <param name="announce">Whether to tell the merchant about the new status. The event is saved with the payment, or not at all.</param>
    Task<bool> TryUpdateAsync(Payment current, Payment next, bool announce, CancellationToken cancellation);

    /// <summary>
    /// Reserves the refund while holding the intent row, so that concurrent refunds cannot together exceed what was captured.
    /// </summary>
    Task CreateRefundAsync(Refund refund, CancellationToken cancellation);

    Task<Refund?> FindRefundAsync(string merchantId, string refundId, CancellationToken cancellation);

    /// <summary>Compare-and-set on the refund status. The merchant is told about the new status.</summary>
    Task<bool> TryUpdateRefundAsync(RefundStatus expected, Refund next, CancellationToken cancellation);

    /// <summary>Looks a payment up by what the processor knows about it. The attempt id wins, because it is known before the processor answers.</summary>
    Task<string?> FindPaymentIdAsync(string merchantId, string connectorAccountId, string? attemptId, string? transactionId, CancellationToken cancellation);

    Task<string?> FindRefundIdAsync(string merchantId, string connectorAccountId, string? refundId, string? connectorRefundId, CancellationToken cancellation);

    /// <summary>Takes payments whose check is due, and schedules the next check for each. Later checks are further apart.</summary>
    Task<IReadOnlyList<(string MerchantId, string PaymentId)>> ClaimDueChecksAsync(int limit, CancellationToken cancellation);

    Task StopCheckingIfSettledAsync(string merchantId, string paymentId, CancellationToken cancellation);
}
