namespace Hyperswitch.Domain;

/// <summary>Status of a payment as the merchant sees it. Wire and database form is the snake_case name.</summary>
public enum IntentStatus
{
    Succeeded,
    Failed,
    Cancelled,
    CancelledPostCapture,
    Processing,
    RequiresCustomerAction,
    RequiresMerchantAction,
    RequiresPaymentMethod,
    RequiresConfirmation,
    RequiresCapture,
    PartiallyCaptured,
    PartiallyCapturedAndCapturable,
    PartiallyAuthorizedAndRequiresCapture,
    PartiallyCapturedAndProcessing,
    Conflicted,
    Expired,
    Review,
}

/// <summary>Status of one try at taking the payment with one processor.</summary>
public enum AttemptStatus
{
    Started,
    AuthenticationFailed,
    RouterDeclined,
    AuthenticationPending,
    AuthenticationSuccessful,
    Authorized,
    AuthorizationFailed,
    Charged,
    Authorizing,
    CodInitiated,
    Voided,
    VoidedPostCharge,
    VoidInitiated,
    CaptureInitiated,
    CaptureFailed,
    VoidFailed,
    AutoRefunded,
    PartialCharged,
    PartiallyAuthorized,
    PartialChargedAndChargeable,
    Unresolved,
    Pending,
    Failure,
    PaymentMethodAwaited,
    ConfirmationAwaited,
    DeviceDataCollectionPending,
    IntegrityFailure,
    Expired,
    CaptureReview,
}

/// <summary>A request to the processor.</summary>
public enum PaymentOperation
{
    Authorize,
    Capture,
    Void,
    Sync,
}

public enum RefundStatus
{
    Failure,
    ManualReview,
    Pending,
    Success,
    TransactionFailure,
}

public enum CaptureMethod
{
    Automatic,
    Manual,
}

public static class StatusMapping
{
    /// <summary>
    /// The intent status is a total function of the attempt status.
    /// Source: <c>impl From&lt;AttemptStatus&gt; for IntentStatus</c>, crates/common_enums/src/transformers.rs.
    /// </summary>
    public static IntentStatus ToIntentStatus(this AttemptStatus status) => status switch
    {
        AttemptStatus.Charged or AttemptStatus.AutoRefunded => IntentStatus.Succeeded,
        AttemptStatus.ConfirmationAwaited => IntentStatus.RequiresConfirmation,
        AttemptStatus.PaymentMethodAwaited => IntentStatus.RequiresPaymentMethod,
        AttemptStatus.Authorized => IntentStatus.RequiresCapture,
        AttemptStatus.AuthenticationPending or AttemptStatus.DeviceDataCollectionPending => IntentStatus.RequiresCustomerAction,
        AttemptStatus.Unresolved => IntentStatus.RequiresMerchantAction,
        AttemptStatus.IntegrityFailure => IntentStatus.Conflicted,
        AttemptStatus.PartialCharged => IntentStatus.PartiallyCaptured,
        AttemptStatus.PartialChargedAndChargeable => IntentStatus.PartiallyCapturedAndCapturable,
        AttemptStatus.Started
            or AttemptStatus.AuthenticationSuccessful
            or AttemptStatus.Authorizing
            or AttemptStatus.CodInitiated
            or AttemptStatus.VoidInitiated
            or AttemptStatus.CaptureInitiated
            or AttemptStatus.Pending => IntentStatus.Processing,
        AttemptStatus.AuthenticationFailed
            or AttemptStatus.AuthorizationFailed
            or AttemptStatus.VoidFailed
            or AttemptStatus.RouterDeclined
            or AttemptStatus.CaptureFailed
            or AttemptStatus.Failure => IntentStatus.Failed,
        AttemptStatus.Voided => IntentStatus.Cancelled,
        AttemptStatus.VoidedPostCharge => IntentStatus.CancelledPostCapture,
        AttemptStatus.Expired => IntentStatus.Expired,
        AttemptStatus.PartiallyAuthorized => IntentStatus.PartiallyAuthorizedAndRequiresCapture,
        AttemptStatus.CaptureReview => IntentStatus.Review,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unmapped attempt status"),
    };
}
