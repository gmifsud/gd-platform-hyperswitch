using Hyperswitch.Domain;

namespace Hyperswitch.Application.Ports;

/// <summary>Full card details. They exist only for the duration of the authorise call and are never stored or logged.</summary>
public sealed record Card(string Number, string ExpiryMonth, string ExpiryYear, string Cvc, string? HolderName)
{
    public CardSummary Summarise() => new(Number[^4..], Number[..6], ExpiryMonth, ExpiryYear, HolderName);

    public override string ToString() => "Card { *** }";
}

public sealed record AuthorizeCommand(
    string ReferenceId, string PaymentId, long Amount, string Currency, CaptureMethod CaptureMethod, Card Card,
    string? CustomerId, string? Description, string? Metadata);

public sealed record CaptureCommand(string ReferenceId, string TransactionId, long AmountToCapture, string Currency, CaptureMethod CaptureMethod);

public sealed record VoidCommand(string ReferenceId, string TransactionId, long Amount, string Currency, string? Reason);

public sealed record SyncCommand(string ReferenceId, string TransactionId, long Amount, string Currency, CaptureMethod CaptureMethod);

public sealed record RefundCommand(string RefundId, string TransactionId, long PaymentAmount, long RefundAmount, string Currency, string? Reason);

public sealed record RefundSyncCommand(string RefundId, string TransactionId, string ConnectorRefundId, long RefundAmount, string Currency);

/// <param name="Status">Null when the processor gave no status, for example when it rejected the request.</param>
/// <param name="HttpStatus">The processor's own HTTP status.</param>
public sealed record PaymentOutcome(AttemptStatus? Status, string? TransactionId, long? CapturedAmount, ConnectorFailure? Failure, int HttpStatus, ChargeDetails? Details = null);

/// <summary>What the processor says about the charge besides its status. A null says nothing, and does not replace an earlier answer.</summary>
/// <param name="CardChecks">JSON: whether the security code and address matched.</param>
public sealed record ChargeDetails(string? NetworkTransactionId, string? CardChecks, bool? ExtendedAuthorizationApplied, bool? OvercaptureEnabled);

public sealed record RefundOutcome(RefundStatus? Status, string? ConnectorRefundId, ConnectorFailure? Failure, int HttpStatus);

/// <param name="Headers">Names as received. The connector service looks them up without regard to case.</param>
public sealed record WebhookDelivery(IDictionary<string, string> Headers, byte[] Body);

public enum EventSubject
{
    /// <summary>Nothing needs to be done.</summary>
    None,
    Payment,
    Refund,

    /// <summary>It matters, but .NET cannot handle it yet.</summary>
    Unsupported,
}

/// <param name="Reference">The id that the router gave the processor: the attempt for a payment, the refund for a refund.</param>
public sealed record ProcessorEvent(EventSubject Subject, string Type, string? Reference, string? TransactionId, string? ConnectorRefundId, bool Verified);

/// <summary>
/// The call may or may not have reached the processor. The money may have moved,
/// so the caller must not treat this as a failure or try again.
/// </summary>
public sealed class ConnectorOutcomeUnknownException(string operation, Exception inner)
    : Exception($"The outcome of the {operation} call to the processor is unknown", inner);

public interface IConnectorGateway
{
    /// <summary>Creates a customer at the processor. Returns null if the processor refuses, because a payment does not need one.
    /// Throws <see cref="ApiException"/> if the processor cannot be reached at all.</summary>
    Task<string?> CreateCustomerAsync(ConnectorAccount account, string referenceId, CancellationToken cancellation);

    Task<PaymentOutcome> AuthorizeAsync(ConnectorAccount account, AuthorizeCommand command, CancellationToken cancellation);
    Task<PaymentOutcome> CaptureAsync(ConnectorAccount account, CaptureCommand command, CancellationToken cancellation);
    Task<PaymentOutcome> VoidAsync(ConnectorAccount account, VoidCommand command, CancellationToken cancellation);
    Task<PaymentOutcome> SyncAsync(ConnectorAccount account, SyncCommand command, CancellationToken cancellation);
    Task<RefundOutcome> RefundAsync(ConnectorAccount account, RefundCommand command, CancellationToken cancellation);
    Task<RefundOutcome> SyncRefundAsync(ConnectorAccount account, RefundSyncCommand command, CancellationToken cancellation);

    /// <summary>Reads the event and says whether its signature is right. If it is not, nothing in it may be acted on.</summary>
    Task<ProcessorEvent> ReadEventAsync(ConnectorAccount account, WebhookDelivery delivery, CancellationToken cancellation);
}
