using System.Reflection;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;

namespace Hyperswitch.Tests;

/// <summary>Webhooks and the background check, for payments and refunds whose outcome was lost.</summary>
public sealed partial class PaymentFlowTests
{
    private const string Account = "mca_test";

    [Fact]
    public async Task A_webhook_settles_an_authorisation_whose_answer_was_lost()
    {
        var payment = await LoseAnswerAsync(() => _payments.CreateAsync(_merchant, Request(), default));
        Assert.Null(payment.ConnectorTransactionId);

        await DeliverAsync(payment);
        var settled = await ReadAsync(payment);
        Assert.Equal((IntentStatus.Succeeded, "pi_test"), (settled.Status, settled.ConnectorTransactionId));
        Assert.Null(await NextCheckAsync(payment));
    }

    [Fact]
    public async Task A_webhook_that_beats_the_answer_does_not_turn_the_charge_into_an_error()
    {
        var request = Request() with { PaymentId = Identifiers.New("pay") };
        _processor.DuringAuthorize = () => DeliverAsync($"{request.PaymentId}_1", "pi_test");

        var payment = await _payments.CreateAsync(_merchant, request, default);
        Assert.Equal(IntentStatus.Succeeded, payment.Status);
        Assert.Equal(1, _processor.Calls["sync"]);
    }

    [Fact]
    public async Task The_transaction_is_kept_when_the_sync_after_a_webhook_fails()
    {
        var payment = await LoseAnswerAsync(() => _payments.CreateAsync(_merchant, Request(), default));
        await LoseAnswerAsync(async () => { await DeliverAsync(payment); return true; });
        Assert.Equal("pi_test", (await ReadAsync(payment)).ConnectorTransactionId);

        await RunDueCheckAsync(payment);
        Assert.Equal(IntentStatus.Succeeded, (await ReadAsync(payment)).Status);
    }

    [Fact]
    public async Task Repeated_and_late_webhooks_change_nothing()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        _processor.SyncStatus = AttemptStatus.Authorized;
        await DeliverAsync(payment);
        await DeliverAsync(payment);
        Assert.Equal(payment.ModifiedAt, (await ReadAsync(payment)).ModifiedAt, TimeSpan.FromMilliseconds(1));
        Assert.False(_processor.Calls.ContainsKey("sync"));
    }

    [Fact]
    public async Task A_webhook_for_another_transaction_does_not_replace_the_known_one()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await DeliverAsync(payment.AttemptId, "pi_other");
        var after = await ReadAsync(payment);
        Assert.Equal(("pi_test", IntentStatus.RequiresCapture), (after.ConnectorTransactionId, after.Status));
    }

    [Fact]
    public async Task A_webhook_from_another_connector_account_does_not_find_the_payment()
    {
        var payment = await LoseAnswerAsync(() => _payments.CreateAsync(_merchant, Request(), default));
        var error = await Assert.ThrowsAsync<ApiException>(() => DeliverAsync(payment.AttemptId, "pi_test", account: "mca_other"));
        Assert.Equal("WE_04", error.Code);
        Assert.Null((await ReadAsync(payment)).ConnectorTransactionId);
    }

    [Fact]
    public async Task An_event_that_cannot_be_handled_is_refused_rather_than_accepted()
    {
        _processor.Event = new(EventSubject.Unsupported, "dispute", null, null, null, Verified: true);
        Assert.Equal(501, (await Assert.ThrowsAsync<ApiException>(() => HandleAsync(_merchant.MerchantId, Account, Delivery, default))).Status);
    }

    [Fact]
    public async Task The_background_check_settles_a_capture_whose_answer_was_lost()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await LoseAnswerAsync(() => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default));
        await RunDueCheckAsync(payment);
        Assert.Equal(IntentStatus.Succeeded, (await ReadAsync(payment)).Status);
        Assert.Null(await NextCheckAsync(payment));
    }

    [Fact]
    public async Task The_background_check_settles_a_void_that_never_reached_the_processor()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await LoseAnswerAsync(() => _payments.CancelAsync(_merchant, payment.PaymentId, null, default));
        _processor.SyncStatus = AttemptStatus.Authorized;
        await RunDueCheckAsync(payment);
        var after = await ReadAsync(payment);
        Assert.Equal((IntentStatus.RequiresCapture, 1000L), (after.Status, after.AmountCapturable));
    }

    [Fact]
    public async Task A_payment_without_a_transaction_is_never_failed_on_a_guess()
    {
        var payment = await LoseAnswerAsync(() => _payments.CreateAsync(_merchant, Request(), default));
        await RunDueCheckAsync(payment);
        Assert.Equal(IntentStatus.Processing, (await ReadAsync(payment)).Status);
        Assert.NotNull(await NextCheckAsync(payment));
        Assert.False(_processor.Calls.ContainsKey("sync"));
    }

    [Fact]
    public async Task Several_instances_check_a_payment_once()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await LoseAnswerAsync(() => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default));
        await MakeDueAsync(payment);
        // Still unsettled afterwards, so only the claim can stop the others.
        _processor.SyncStatus = AttemptStatus.CaptureInitiated;
        await Task.WhenAll(Enumerable.Range(0, Rivals).Select(_ => _reconciliation.RunAsync(default)));
        Assert.Equal(1, _processor.Calls["sync"]);
    }

    [Fact]
    public async Task A_webhook_settles_a_refund_whose_answer_was_lost()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        var refund = await LoseAnswerAsync(() => _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 300, null, null), default));
        await RunDueCheckAsync(payment);
        Assert.NotNull(await NextCheckAsync(payment));

        await DeliverRefundAsync(refund);
        Assert.Equal((RefundStatus.Success, "re_test"), await ReadAsync(refund));
        await RunDueCheckAsync(payment);
        Assert.Null(await NextCheckAsync(payment));
    }

    [Fact]
    public async Task A_refund_that_fails_after_it_succeeded_can_be_made_again()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        var refund = await _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 1000, null, null), default);
        _processor.RefundSyncStatus = RefundStatus.Failure;
        await DeliverRefundAsync(refund);
        Assert.Equal(RefundStatus.Failure, (await ReadAsync(refund)).Status);
        Assert.Equal("0", await ScalarAsync("select state_metadata ->> 'total_refunded_amount' from payment_intent where payment_id = $1", payment.PaymentId));

        await _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 1000, null, null), default);
    }

    private async Task HandleAsync(string merchantId, string account, WebhookDelivery delivery, CancellationToken cancellation) =>
        await _webhooks.ApplyAsync(await _webhooks.FindAsync(merchantId, account, delivery, cancellation), cancellation);

    private static WebhookDelivery Delivery => new(new Dictionary<string, string>(), []);

    private Task DeliverAsync(Payment payment) => DeliverAsync(payment.AttemptId, "pi_test");

    private async Task DeliverAsync(string attemptId, string transactionId, string account = Account)
    {
        _processor.Event = new(EventSubject.Payment, "payment", attemptId, transactionId, null, Verified: true);
        await HandleAsync(_merchant.MerchantId, account, Delivery, default);
    }

    private async Task DeliverRefundAsync(Refund refund)
    {
        _processor.Event = new(EventSubject.Refund, "refund", refund.RefundId, null, "re_test", Verified: true);
        await HandleAsync(_merchant.MerchantId, Account, Delivery, default);
    }

    private async Task<T> LoseAnswerAsync<T>(Func<Task<T>> call)
    {
        _processor.Unreachable = true;
        var result = await call();
        _processor.Unreachable = false;
        return result;
    }

    private Task<Payment> ReadAsync(Payment payment) => _payments.RetrieveAsync(_merchant, payment.PaymentId, forceSync: false, default);

    private async Task<(RefundStatus Status, string? Id)> ReadAsync(Refund refund)
    {
        var current = await _refunds.RetrieveAsync(_merchant, refund.RefundId, forceSync: false, default);
        return (current.Status, current.ConnectorRefundId);
    }

    private async Task RunDueCheckAsync(Payment payment)
    {
        await MakeDueAsync(payment);
        await _reconciliation.RunAsync(default);
    }

    /// <summary>Only if a check was scheduled, so that a test cannot pass without one.</summary>
    private async Task MakeDueAsync(Payment payment) => Assert.NotNull(await ScalarAsync(
        "update dotnet.payment_ownership set next_check_at = '2000-01-01' where payment_id = $1 and next_check_at is not null returning payment_id", payment.PaymentId));

    private Task<object?> NextCheckAsync(Payment payment) => ScalarAsync("select next_check_at from dotnet.payment_ownership where payment_id = $1", payment.PaymentId);

    private async Task<object?> ScalarAsync(string sql, string paymentId)
    {
        await using var command = _database.CreateCommand(sql);
        command.Parameters.Add(new() { Value = paymentId });
        return await command.ExecuteScalarAsync() is var value && value is DBNull ? null : value;
    }

    /// <summary>The database can hold other people's payments. This keeps the tests from settling them with a fake processor.</summary>
    public class ChecksOfOneMerchant : DispatchProxy
    {
        private IPaymentStore _store = null!;
        private string _merchantId = null!;

        public static IPaymentStore Of(IPaymentStore store, string merchantId)
        {
            var proxy = Create<IPaymentStore, ChecksOfOneMerchant>();
            ((ChecksOfOneMerchant)(object)proxy)._store = store;
            ((ChecksOfOneMerchant)(object)proxy)._merchantId = merchantId;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var result = method!.Invoke(_store, arguments);
            return result is Task<IReadOnlyList<(string MerchantId, string PaymentId)>> due ? FilterAsync(due) : result;
        }

        private async Task<IReadOnlyList<(string MerchantId, string PaymentId)>> FilterAsync(Task<IReadOnlyList<(string MerchantId, string PaymentId)>> due) =>
            (await due).Where(check => check.MerchantId == _merchantId).ToList();
    }
}
