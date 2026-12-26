using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Microsoft.Extensions.Logging;

namespace Hyperswitch.Application;

public sealed record CreateRefund(string? RefundId, string PaymentId, long? Amount, string? Reason, string? Metadata);

public sealed partial class RefundService(
    IPaymentStore store, IMerchantDirectory merchants, IConnectorGateway connectors, IPaymentLock locks,
    TimeProvider clock, ILogger<RefundService> logger)
{
    public async Task<Refund> CreateAsync(Merchant merchant, CreateRefund request, CancellationToken cancellation)
    {
        await using var held = await locks.AcquireAsync(merchant.MerchantId, request.PaymentId, cancellation);
        var payment = await store.FindAsync(merchant.MerchantId, request.PaymentId, cancellation) ?? throw ApiException.PaymentNotFound();

        if (!PaymentRules.CanRefund(payment.Status))
            throw ApiException.UnexpectedState("refund", "status", payment.Status.ToSnakeCase(), "succeeded, partially_captured");
        var amount = request.Amount ?? payment.AmountCaptured ?? throw new InvalidOperationException($"Payment {payment.PaymentId} succeeded without a captured amount");
        if (amount <= 0) throw ApiException.InvalidFormat("amount", "positive integer");

        var account = await merchants.FindConnectorAsync(merchant.MerchantId, payment.ConnectorAccountId!, cancellation)
            ?? throw new InvalidOperationException($"The connector account of payment {payment.PaymentId} no longer exists");

        var now = Now();
        var refund = new Refund
        {
            RefundId = request.RefundId ?? Identifiers.New("ref"),
            InternalReferenceId = Identifiers.New("refid"),
            PaymentId = payment.PaymentId,
            MerchantId = payment.MerchantId,
            OrganizationId = payment.OrganizationId,
            ProfileId = payment.ProfileId,
            AttemptId = payment.AttemptId,
            Connector = account.ConnectorName,
            ConnectorAccountId = account.Id,
            ConnectorTransactionId = payment.ConnectorTransactionId!,
            PaymentAmount = payment.Amount,
            Amount = amount,
            Currency = payment.Currency,
            Status = RefundStatus.Pending,
            Reason = request.Reason,
            Metadata = request.Metadata,
            CreatedAt = now,
            ModifiedAt = now,
        };
        await store.CreateRefundAsync(refund, cancellation);

        // As with payments, a caller that disconnects must not leave a refund unrecorded.
        return await SettleAsync(refund, syncing: false, () => connectors.RefundAsync(account,
            new RefundCommand(refund.RefundId, refund.ConnectorTransactionId, refund.PaymentAmount, amount, refund.Currency, refund.Reason), CancellationToken.None));
    }

    public async Task<Refund> RetrieveAsync(Merchant merchant, string refundId, bool forceSync, CancellationToken cancellation)
    {
        var refund = await store.FindRefundAsync(merchant.MerchantId, refundId, cancellation) ?? throw ApiException.RefundNotFound();
        return forceSync && refund is { Status: RefundStatus.Pending, ConnectorRefundId: { } connectorRefundId }
            ? await SyncAsync(refund, connectorRefundId, cancellation)
            : refund;
    }

    /// <summary>
    /// Brings a refund up to date with the processor, without a request from the merchant.
    /// A refund that succeeded is checked as well, because the customer's bank can still send it back.
    /// </summary>
    /// <param name="connectorRefundId">The refund that a verified event named. It is saved if the answer to the refund was lost.</param>
    public async Task ReconcileAsync(string merchantId, string refundId, string? connectorRefundId, CancellationToken cancellation)
    {
        var paymentId = (await store.FindRefundAsync(merchantId, refundId, cancellation) ?? throw ApiException.WebhookResourceNotFound()).PaymentId;
        await using var held = await locks.AcquireAsync(merchantId, paymentId, cancellation);
        var refund = await store.FindRefundAsync(merchantId, refundId, cancellation) ?? throw ApiException.WebhookResourceNotFound();

        if (refund.Status is not (RefundStatus.Pending or RefundStatus.Success)) return;
        if ((refund.ConnectorRefundId ?? connectorRefundId) is { } known) await SyncAsync(refund, known, cancellation);
        else LogNoConnectorRefund(refundId);
    }

    private async Task<Refund> SyncAsync(Refund refund, string connectorRefundId, CancellationToken cancellation)
    {
        var account = await merchants.FindConnectorAsync(refund.MerchantId, refund.ConnectorAccountId, cancellation)
            ?? throw new InvalidOperationException($"The connector account of refund {refund.RefundId} no longer exists");
        return await SettleAsync(refund, syncing: true, () => connectors.SyncRefundAsync(account,
            new RefundSyncCommand(refund.RefundId, refund.ConnectorTransactionId, connectorRefundId, refund.Amount, refund.Currency), CancellationToken.None));
    }

    private async Task<Refund> SettleAsync(Refund refund, bool syncing, Func<Task<RefundOutcome>> call)
    {
        RefundOutcome outcome;
        try
        {
            outcome = await call();
        }
        catch (ConnectorOutcomeUnknownException exception)
        {
            LogUnknownOutcome(exception, syncing ? "sync" : "creation", refund.RefundId);
            return refund;
        }

        var next = refund with
        {
            Status = outcome.Status ?? PaymentRules.WhenRefundRejected(syncing, outcome.HttpStatus, refund.Status),
            ConnectorRefundId = outcome.ConnectorRefundId ?? refund.ConnectorRefundId,
            SentToGateway = true,
            Failure = outcome.Failure,
            ModifiedAt = Now(),
        };
        if (await store.TryUpdateRefundAsync(refund.Status, next, CancellationToken.None)) return next;

        // The processor's event can have recorded the same result already.
        var current = await store.FindRefundAsync(refund.MerchantId, refund.RefundId, CancellationToken.None);
        return current is not null && current.Status == next.Status && current.ConnectorRefundId == next.ConnectorRefundId
            ? current
            : throw new InvalidOperationException($"Refund {refund.RefundId} changed while the processor was handling it");
    }

    private DateTime Now() => DateTime.SpecifyKind(clock.GetUtcNow().UtcDateTime, DateTimeKind.Unspecified);

    [LoggerMessage(LogLevel.Error, "Refund {RefundId} is unsettled and the processor's id for it is unknown. Unless its webhook arrives, search the processor for this refund id")]
    private partial void LogNoConnectorRefund(string refundId);

    [LoggerMessage(LogLevel.Error, "The outcome of {Operation} for refund {RefundId} is unknown. It stays pending, and its amount stays reserved")]
    private partial void LogUnknownOutcome(Exception exception, string operation, string refundId);
}
