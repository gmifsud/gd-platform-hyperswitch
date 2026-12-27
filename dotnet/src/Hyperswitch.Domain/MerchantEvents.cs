namespace Hyperswitch.Domain;

/// <summary>What a merchant is told when a payment or refund reaches a status. Source: crates/common_enums/src/transformers.rs.</summary>
public static class MerchantEvents
{
    /// <returns>Rust's name for the event, or null if the merchant is not told.</returns>
    public static string? Of(IntentStatus status) => status switch
    {
        IntentStatus.Succeeded => "payment_succeeded",
        IntentStatus.Failed => "payment_failed",
        IntentStatus.Processing or IntentStatus.PartiallyCapturedAndProcessing => "payment_processing",
        IntentStatus.RequiresMerchantAction or IntentStatus.RequiresCustomerAction or IntentStatus.Conflicted or IntentStatus.Review => "action_required",
        IntentStatus.Cancelled => "payment_cancelled",
        IntentStatus.CancelledPostCapture => "payment_cancelled_post_capture",
        IntentStatus.Expired => "payment_expired",
        IntentStatus.PartiallyCaptured or IntentStatus.PartiallyCapturedAndCapturable => "payment_captured",
        IntentStatus.RequiresCapture => "payment_authorized",
        IntentStatus.PartiallyAuthorizedAndRequiresCapture => "payment_partially_authorized",
        IntentStatus.RequiresPaymentMethod or IntentStatus.RequiresConfirmation => null,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static string? Of(RefundStatus status) => status switch
    {
        RefundStatus.Success => "refund_succeeded",
        RefundStatus.Failure => "refund_failed",
        RefundStatus.ManualReview => "refund_review",
        _ => null,
    };
}
