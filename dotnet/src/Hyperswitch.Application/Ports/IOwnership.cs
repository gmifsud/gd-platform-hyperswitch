namespace Hyperswitch.Application.Ports;

/// <summary>Tells the payments of .NET from those of the Rust router, which uses the same tables.</summary>
public interface IOwnership
{
    /// <summary>Whether .NET may create this merchant's payments: the merchant is rolled out, and its only card connector is one that .NET supports.</summary>
    Task<bool> TakesNewPaymentsAsync(string merchantId, string? profileId, CancellationToken cancellation);

    /// <summary>Whether .NET owns a payment, or the payment of a refund, with any of these ids.</summary>
    /// <param name="merchantId">Null if the caller is unknown. Payments and refunds of every merchant then count.</param>
    Task<bool> OwnsAnyAsync(string? merchantId, IReadOnlyCollection<string> ids, CancellationToken cancellation);

    Task<bool> OwnsPaymentsOfAsync(string merchantId, CancellationToken cancellation);
}
