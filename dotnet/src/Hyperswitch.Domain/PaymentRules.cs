namespace Hyperswitch.Domain;

/// <summary>Arithmetic and state rules, free of I/O. Amounts are in minor units.</summary>
public static class PaymentRules
{
    /// <summary>Rust: refund.max_attempts. The router compares with "greater than" before inserting, so one more is allowed.</summary>
    public const int MaxEarlierRefunds = 10;

    public static bool CanCapture(IntentStatus status) => status
        is IntentStatus.RequiresCapture
        or IntentStatus.PartiallyCapturedAndCapturable
        or IntentStatus.PartiallyAuthorizedAndRequiresCapture;

    public static bool CanRefund(IntentStatus status) => status is IntentStatus.Succeeded or IntentStatus.PartiallyCaptured;

    /// <summary>A status from which a void changes nothing at the processor, because nothing was sent there.</summary>
    public static bool IsBeforeAuthorization(IntentStatus status) => status
        is IntentStatus.RequiresPaymentMethod
        or IntentStatus.RequiresConfirmation;

    public static bool CanConfirm(IntentStatus status) => IsBeforeAuthorization(status);

    /// <summary>A final capture of less than the authorised amount leaves the payment partially charged.</summary>
    public static AttemptStatus AfterCapture(AttemptStatus reported, long captured, long authorized) =>
        reported == AttemptStatus.Charged && captured < authorized ? AttemptStatus.PartialCharged : reported;

    /// <summary>
    /// The attempt status when the processor answers with an error and no status of its own.
    /// A server error can hide a success, so it is never read as a failure.
    /// Source: <c>PostUpdateTracker</c>, crates/router/src/core/payments/operations/payment_response.rs.
    /// </summary>
    /// <param name="previous">The status before the request was sent.</param>
    public static AttemptStatus WhenRejected(PaymentOperation operation, int httpStatus, AttemptStatus previous) => (operation, httpStatus) switch
    {
        (PaymentOperation.Sync, >= 200 and < 300) => AttemptStatus.Failure,
        (PaymentOperation.Sync, _) => previous,
        (_, >= 500 and <= 511) => AttemptStatus.Pending,
        (PaymentOperation.Capture, 429) => previous,
        _ => AttemptStatus.Failure,
    };

    /// <summary>The refund status when the processor answers with an error. Source: crates/router/src/core/refunds.rs.</summary>
    public static RefundStatus WhenRefundRejected(bool syncing, int httpStatus, RefundStatus previous) => (syncing, httpStatus) switch
    {
        (false, >= 500 and <= 511) => RefundStatus.Pending,
        (false, _) or (true, >= 200 and < 300) => RefundStatus.Failure,
        _ => previous,
    };

    /// <summary>What can still be refunded. Pending refunds count as spent, because they may yet succeed.</summary>
    public static long Refundable(long captured, IEnumerable<(long Amount, RefundStatus Status)> refunds) =>
        captured - refunds
            .Where(refund => refund.Status is not (RefundStatus.Failure or RefundStatus.TransactionFailure))
            .Sum(refund => refund.Amount);
}
