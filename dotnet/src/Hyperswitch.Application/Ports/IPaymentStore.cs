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
    Task<bool> TryUpdateAsync(Payment current, Payment next, CancellationToken cancellation);

    /// <summary>
    /// Reserves the refund while holding the intent row, so that concurrent refunds cannot together exceed what was captured.
    /// </summary>
    Task CreateRefundAsync(Refund refund, CancellationToken cancellation);

    Task<Refund?> FindRefundAsync(string merchantId, string refundId, CancellationToken cancellation);

    /// <summary>Compare-and-set on the refund status.</summary>
    Task<bool> TryUpdateRefundAsync(RefundStatus expected, Refund next, CancellationToken cancellation);
}
