namespace Hyperswitch.Application.Ports;

public interface IPaymentLock
{
    /// <summary>Holds the payment until disposed. Throws <see cref="ApiException"/> when another request keeps holding it.</summary>
    Task<IAsyncDisposable> AcquireAsync(string merchantId, string paymentId, CancellationToken cancellation);
}
