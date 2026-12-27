using Hyperswitch.Domain;

namespace Hyperswitch.Application;

/// <summary>A payment intent together with its active attempt.</summary>
public sealed record Payment
{
    public required string PaymentId { get; init; }
    public required string MerchantId { get; init; }
    public required string OrganizationId { get; init; }
    public required string ProfileId { get; init; }
    public required string AttemptId { get; init; }
    public required IntentStatus Status { get; init; }
    public required AttemptStatus AttemptStatus { get; init; }
    public required long Amount { get; init; }
    public required string Currency { get; init; }
    public required CaptureMethod CaptureMethod { get; init; }
    public required string ClientSecret { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ModifiedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }

    public string? Description { get; init; }
    public string? ReturnUrl { get; init; }

    /// <summary>JSON, as the merchant sent it.</summary>
    public string? Metadata { get; init; }

    public string? PaymentMethodType { get; init; }

    /// <summary>Null until a card is supplied.</summary>
    public CardSummary? Card { get; init; }

    public string? Connector { get; init; }
    public string? ConnectorAccountId { get; init; }
    public string? ConnectorTransactionId { get; init; }
    public long? AmountToCapture { get; init; }
    public long? AmountCaptured { get; init; }
    public long AmountCapturable { get; init; }
    public string? CancellationReason { get; init; }
    public ConnectorFailure? Failure { get; init; }
    public bool MerchantChoseId { get; init; }

    /// <summary>The router's own "confirm" column. It records how the payment was created, not whether it is confirmed now.</summary>
    public bool ConfirmedOnCreate { get; init; }

    /// <summary>The card network's own id for the charge.</summary>
    public string? NetworkTransactionId { get; init; }
    public bool? ExtendedAuthorizationApplied { get; init; }
    public bool? OvercaptureEnabled { get; init; }

    /// <summary>Known only to the request that authorised the payment. The router does not store it.</summary>
    public string? ConnectorCustomerId { get; init; }

    /// <summary>Loaded when the payment is retrieved.</summary>
    public IReadOnlyList<Refund> Refunds { get; init; } = [];

    /// <summary>Whether a card was supplied, and so a processor chosen.</summary>
    public bool IsConfirmed => Connector is not null;
}

/// <summary>The card details that are safe to keep.</summary>
/// <param name="Bin">The first six digits, which identify the issuer.</param>
/// <param name="Checks">JSON from the processor: whether the security code and address matched.</param>
public sealed record CardSummary(string Last4, string Bin, string ExpiryMonth, string ExpiryYear, string? HolderName, string? Checks = null);

/// <summary>Why the processor refused, as reported to the merchant.</summary>
public sealed record ConnectorFailure(string Code, string Message, string? Reason, string? IssuerCode, string? IssuerMessage, string? NetworkAdviceCode)
{
    /// <summary>
    /// The router maps processor codes to its own through a table that merchants fill in. That table is not ported,
    /// so every failure gets the router's fallback. Source: crates/router/src/consts.rs.
    /// </summary>
    public const string UnifiedCode = "UE_9000";
    public const string UnifiedMessage = "Something went wrong";
}

public sealed record Refund
{
    public required string RefundId { get; init; }
    public required string InternalReferenceId { get; init; }
    public required string PaymentId { get; init; }
    public required string MerchantId { get; init; }
    public required string OrganizationId { get; init; }
    public required string ProfileId { get; init; }
    public required string AttemptId { get; init; }
    public required string Connector { get; init; }
    public required string ConnectorAccountId { get; init; }
    public required string ConnectorTransactionId { get; init; }
    public required long PaymentAmount { get; init; }
    public required long Amount { get; init; }
    public required string Currency { get; init; }
    public required RefundStatus Status { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ModifiedAt { get; init; }
    public string? Reason { get; init; }
    public string? Metadata { get; init; }
    public string? ConnectorRefundId { get; init; }
    public bool SentToGateway { get; init; }
    public ConnectorFailure? Failure { get; init; }
}
