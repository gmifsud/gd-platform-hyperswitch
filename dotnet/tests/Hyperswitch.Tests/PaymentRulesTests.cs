using Hyperswitch.Domain;

namespace Hyperswitch.Tests;

public class PaymentRulesTests
{
    [Theory]
    // A server error may hide a success, so it is not a failure.
    [InlineData(PaymentOperation.Authorize, 500, AttemptStatus.Pending)]
    [InlineData(PaymentOperation.Capture, 503, AttemptStatus.Pending)]
    [InlineData(PaymentOperation.Void, 511, AttemptStatus.Pending)]
    [InlineData(PaymentOperation.Authorize, 402, AttemptStatus.Failure)]
    [InlineData(PaymentOperation.Capture, 400, AttemptStatus.Failure)]
    // Rate limited: the processor did nothing.
    [InlineData(PaymentOperation.Capture, 429, AttemptStatus.Authorized)]
    [InlineData(PaymentOperation.Sync, 200, AttemptStatus.Failure)]
    [InlineData(PaymentOperation.Sync, 404, AttemptStatus.Authorized)]
    [InlineData(PaymentOperation.Sync, 500, AttemptStatus.Authorized)]
    public void Rejection_without_a_status(PaymentOperation operation, int httpStatus, AttemptStatus expected) =>
        Assert.Equal(expected, PaymentRules.WhenRejected(operation, httpStatus, AttemptStatus.Authorized));

    [Fact]
    public void Pending_refunds_count_as_spent_and_failed_ones_do_not() =>
        Assert.Equal(300, PaymentRules.Refundable(1000,
        [
            (200, RefundStatus.Success), (500, RefundStatus.Pending), (400, RefundStatus.Failure), (100, RefundStatus.TransactionFailure),
        ]));

    [Theory]
    [InlineData(AttemptStatus.Charged, 2500, AttemptStatus.PartialCharged)]
    [InlineData(AttemptStatus.Charged, 6500, AttemptStatus.Charged)]
    [InlineData(AttemptStatus.Pending, 2500, AttemptStatus.Pending)]
    public void Capture_of_less_than_the_authorised_amount_is_partial(AttemptStatus reported, long captured, AttemptStatus expected) =>
        Assert.Equal(expected, PaymentRules.AfterCapture(reported, captured, 6500));
}
