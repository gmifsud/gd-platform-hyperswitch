using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Microsoft.Extensions.Logging;

namespace Hyperswitch.Application;

public sealed record CreatePayment(
    string? PaymentId, long Amount, string Currency, CaptureMethod CaptureMethod, string? ProfileId,
    string? Description, string? ReturnUrl, string? Metadata, ConfirmPayment? Confirmation);

public sealed record ConfirmPayment(Card Card, string? PaymentMethodType);

/// <summary>
/// Card payments. Every step that can move money follows the same order:
/// take the lock, claim the payment by writing an in-flight status, call the processor, record the outcome.
/// The claim makes a second caller fail even if the lock has expired, and leaves evidence if the process dies midway.
/// </summary>
public sealed partial class PaymentService(
    IPaymentStore store, IMerchantDirectory merchants, IConnectorGateway connectors, IPaymentLock locks,
    TimeProvider clock, ILogger<PaymentService> logger)
{
    /// <summary>Rust: DEFAULT_SESSION_EXPIRY.</summary>
    private static readonly TimeSpan SessionExpiry = TimeSpan.FromMinutes(15);

    private const string PostgresOnly = "postgres_only";

    public async Task<Payment> CreateAsync(Merchant merchant, CreatePayment request, CancellationToken cancellation)
    {
        if (merchant.StorageScheme != PostgresOnly) throw ApiException.NotSupported("The Redis KV storage mode");
        var profileId = request.ProfileId ?? merchant.DefaultProfileId ?? throw ApiException.MissingField("profile_id");

        var paymentId = request.PaymentId ?? Identifiers.New("pay");
        var now = Now();
        var payment = new Payment
        {
            PaymentId = paymentId,
            MerchantId = merchant.MerchantId,
            OrganizationId = merchant.OrganizationId,
            ProfileId = profileId,
            AttemptId = $"{paymentId}_1",
            Status = request.Confirmation is null ? IntentStatus.RequiresPaymentMethod : IntentStatus.RequiresConfirmation,
            AttemptStatus = request.Confirmation is null ? AttemptStatus.PaymentMethodAwaited : AttemptStatus.ConfirmationAwaited,
            Amount = request.Amount,
            Currency = request.Currency,
            CaptureMethod = request.CaptureMethod,
            ClientSecret = Identifiers.New($"{paymentId}_secret"),
            CreatedAt = now,
            ModifiedAt = now,
            ExpiresAt = now + SessionExpiry,
            Description = request.Description,
            ReturnUrl = request.ReturnUrl,
            Metadata = request.Metadata,
            MerchantChoseId = request.PaymentId is not null,
            ConfirmedOnCreate = request.Confirmation is not null,
        };

        await using var held = await locks.AcquireAsync(merchant.MerchantId, paymentId, cancellation);
        await store.CreateAsync(payment, cancellation);
        return request.Confirmation is { } confirmation ? await AuthorizeAsync(payment, confirmation, cancellation) : payment;
    }

    public async Task<Payment> ConfirmAsync(Merchant merchant, string paymentId, ConfirmPayment? confirmation, CancellationToken cancellation)
    {
        await using var held = await locks.AcquireAsync(merchant.MerchantId, paymentId, cancellation);
        var payment = await FindAsync(merchant, paymentId, cancellation);
        if (!PaymentRules.CanConfirm(payment.Status)) throw CannotBecause("confirm", payment.Status, payment.Status == IntentStatus.Failed ? ", you can enable `manual_retry` in profile to try this payment again" : "");
        if (confirmation is null) throw ApiException.InvalidRequestData("A payment token or payment method data or ctp service details is required");
        return await AuthorizeAsync(payment, confirmation, cancellation);
    }

    public async Task<Payment> CaptureAsync(Merchant merchant, string paymentId, long? requested, CancellationToken cancellation)
    {
        await using var held = await locks.AcquireAsync(merchant.MerchantId, paymentId, cancellation);
        var payment = await FindAsync(merchant, paymentId, cancellation);

        if (!PaymentRules.CanCapture(payment.Status))
            throw ApiException.UnexpectedState("captured", "payment.status", payment.Status.ToSnakeCase(), "requires_capture, partially_captured_and_capturable, processing");
        if (requested <= 0) throw ApiException.InvalidFormat("amount", "positive integer");
        if (requested > payment.AmountCapturable) throw ApiException.InvalidRequestData("amount_to_capture is greater than amount");

        var amount = requested ?? payment.AmountCapturable;
        var account = await AccountOfAsync(payment, cancellation);
        var claimed = await ClaimAsync(payment, payment with { AttemptStatus = AttemptStatus.CaptureInitiated, AmountToCapture = requested }, "captured", cancellation);

        return await SettleAsync(payment, claimed, PaymentOperation.Capture,
            () => connectors.CaptureAsync(account, new CaptureCommand(payment.AttemptId, TransactionOf(payment), amount, payment.Currency, payment.CaptureMethod), CancellationToken.None),
            (next, _) => next with { AttemptStatus = PaymentRules.AfterCapture(next.AttemptStatus, amount, payment.Amount) });
    }

    public async Task<Payment> CancelAsync(Merchant merchant, string paymentId, string? reason, CancellationToken cancellation)
    {
        await using var held = await locks.AcquireAsync(merchant.MerchantId, paymentId, cancellation);
        var payment = await FindAsync(merchant, paymentId, cancellation);

        if (PaymentRules.IsBeforeAuthorization(payment.Status))
            return await ClaimAsync(payment, payment with { AttemptStatus = AttemptStatus.Voided, AmountCapturable = 0, CancellationReason = reason }, "cancelled", cancellation);
        if (payment.Status != IntentStatus.RequiresCapture) throw CannotBecause("cancel", payment.Status);

        var account = await AccountOfAsync(payment, cancellation);
        var claimed = await ClaimAsync(payment, payment with { AttemptStatus = AttemptStatus.VoidInitiated, CancellationReason = reason }, "cancelled", cancellation);

        return await SettleAsync(payment, claimed, PaymentOperation.Void,
            () => connectors.VoidAsync(account, new VoidCommand(payment.AttemptId, TransactionOf(payment), payment.Amount, payment.Currency, reason), CancellationToken.None));
    }

    public async Task<Payment> RetrieveAsync(Merchant merchant, string paymentId, bool forceSync, CancellationToken cancellation)
    {
        if (!forceSync) return await FindAsync(merchant, paymentId, cancellation);

        await using var held = await locks.AcquireAsync(merchant.MerchantId, paymentId, cancellation);
        var payment = await FindAsync(merchant, paymentId, cancellation);
        return payment.ConnectorTransactionId is null || !NeedsSync(payment.Status) ? payment : await SyncAsync(payment, cancellation);
    }

    /// <summary>Brings an unsettled payment up to date with the processor, without a request from the merchant.</summary>
    /// <param name="transactionId">The transaction that a verified event named. It is saved if the authorisation's answer was lost.</param>
    public async Task<Payment> ReconcileAsync(string merchantId, string paymentId, string? transactionId, CancellationToken cancellation)
    {
        await using var held = await locks.AcquireAsync(merchantId, paymentId, cancellation);
        var payment = await store.FindAsync(merchantId, paymentId, cancellation) ?? throw ApiException.PaymentNotFound();

        if (payment.ConnectorTransactionId is { } known && transactionId is not null && known != transactionId)
        {
            LogSecondTransaction(paymentId, known, transactionId);
            return payment;
        }
        if (!NeedsSync(payment.Status)) return payment;
        if ((payment.ConnectorTransactionId ?? transactionId) is not { } transaction)
        {
            LogNoTransaction(paymentId, payment.AttemptId);
            return payment;
        }
        // Saved before the call, so that a failed sync does not lose it again.
        if (payment.ConnectorTransactionId is null)
            payment = await ClaimAsync(payment, payment with { ConnectorTransactionId = transaction }, "updated", cancellation);
        return await SyncAsync(payment, cancellation);
    }

    private async Task<Payment> SyncAsync(Payment payment, CancellationToken cancellation)
    {
        var account = await AccountOfAsync(payment, cancellation);
        return await SettleAsync(payment, payment, PaymentOperation.Sync,
            () => connectors.SyncAsync(account, new SyncCommand(payment.AttemptId, TransactionOf(payment), payment.Amount, payment.Currency, payment.CaptureMethod), CancellationToken.None),
            (next, outcome) => next with { AttemptStatus = PaymentRules.AfterCapture(next.AttemptStatus, outcome.CapturedAmount ?? payment.AmountToCapture ?? payment.Amount, payment.Amount) });
    }

    private async Task<Payment> AuthorizeAsync(Payment payment, ConfirmPayment confirmation, CancellationToken cancellation)
    {
        var account = await RouteAsync(payment, cancellation);
        // Before the claim, because no money moves here: if this fails, the payment can simply be confirmed again.
        var customerId = await connectors.CreateCustomerAsync(account, payment.AttemptId, cancellation);
        var claimed = await ClaimAsync(payment, payment with
        {
            AttemptStatus = AttemptStatus.Pending,
            Connector = account.ConnectorName,
            ConnectorAccountId = account.Id,
            PaymentMethodType = confirmation.PaymentMethodType,
            Card = confirmation.Card.Summarise(),
            ConnectorCustomerId = customerId,
        }, "confirmed", cancellation);

        var command = new AuthorizeCommand(
            payment.AttemptId, payment.PaymentId, payment.Amount, payment.Currency, payment.CaptureMethod, confirmation.Card,
            customerId, payment.Description, payment.Metadata);

        return await SettleAsync(payment, claimed, PaymentOperation.Authorize,
            () => connectors.AuthorizeAsync(account, command, CancellationToken.None),
            (next, outcome) => next with { ConnectorTransactionId = outcome.TransactionId });
    }

    /// <summary>Routing rules are not ported, so the choice must be unambiguous.</summary>
    private async Task<ConnectorAccount> RouteAsync(Payment payment, CancellationToken cancellation) =>
        await merchants.ListCardConnectorsAsync(payment.MerchantId, payment.ProfileId, cancellation) switch
        {
            [var only] => only,
            [] => throw ApiException.NoEligibleConnector(),
            _ => throw ApiException.NotSupported("Routing between several card connectors"),
        };

    private async Task<Payment> ClaimAsync(Payment current, Payment next, string flow, CancellationToken cancellation)
    {
        var claimed = Stamp(next);
        // A payment that is still in flight has no result to announce. A cancellation before authorisation is final at once.
        return await store.TryUpdateAsync(current, claimed, announce: claimed.Status != IntentStatus.Processing, cancellation)
            ? claimed
            : throw ApiException.UnexpectedState(flow, "status", "changed by another request", current.Status.ToSnakeCase());
    }

    /// <summary>
    /// Calls the processor and records the result. From here on the caller's cancellation is ignored:
    /// a client that disconnects must not leave a charge unrecorded.
    /// </summary>
    /// <param name="before">The payment before it was claimed for this operation.</param>
    private async Task<Payment> SettleAsync(
        Payment before, Payment claimed, PaymentOperation operation, Func<Task<PaymentOutcome>> call, Func<Payment, PaymentOutcome, Payment>? adjust = null)
    {
        PaymentOutcome outcome;
        try
        {
            outcome = await call();
        }
        catch (ConnectorOutcomeUnknownException exception)
        {
            LogUnknownOutcome(exception, operation, claimed.PaymentId);
            return claimed;
        }

        var next = claimed with
        {
            AttemptStatus = outcome.Status ?? PaymentRules.WhenRejected(operation, outcome.HttpStatus, before.AttemptStatus),
            Failure = outcome.Failure,
        };
        if (outcome.Details is { } details) next = WithDetails(next, details);
        if (adjust is not null) next = adjust(next, outcome);
        next = WithAmounts(Stamp(next), outcome);
        if (await store.TryUpdateAsync(claimed, next, announce: true, CancellationToken.None)) return next;

        // The processor's event can arrive before its answer, and can then have recorded the same result already.
        var current = await store.FindAsync(claimed.MerchantId, claimed.PaymentId, CancellationToken.None);
        if (current is not null && current.AttemptStatus == next.AttemptStatus && current.ConnectorTransactionId == next.ConnectorTransactionId) return current;

        LogLostUpdate(operation, claimed.PaymentId, next.Status.ToSnakeCase());
        throw new InvalidOperationException($"Payment {claimed.PaymentId} changed while the processor was handling its {operation}");
    }

    private static Payment WithDetails(Payment payment, ChargeDetails details) => payment with
    {
        NetworkTransactionId = details.NetworkTransactionId ?? payment.NetworkTransactionId,
        ExtendedAuthorizationApplied = details.ExtendedAuthorizationApplied ?? payment.ExtendedAuthorizationApplied,
        OvercaptureEnabled = details.OvercaptureEnabled ?? payment.OvercaptureEnabled,
        Card = payment.Card is { } card ? card with { Checks = details.CardChecks ?? card.Checks } : null,
    };

    private static Payment WithAmounts(Payment payment, PaymentOutcome outcome) => payment.Status switch
    {
        IntentStatus.Succeeded or IntentStatus.PartiallyCaptured => payment with
        {
            AmountCaptured = outcome.CapturedAmount ?? payment.AmountToCapture ?? payment.Amount,
            AmountCapturable = 0,
        },
        IntentStatus.RequiresCapture => payment with { AmountCapturable = payment.Amount },
        IntentStatus.Failed or IntentStatus.Cancelled => payment with { AmountCapturable = 0 },
        _ => payment,
    };

    private Payment Stamp(Payment payment) => payment with { Status = payment.AttemptStatus.ToIntentStatus(), ModifiedAt = Now() };

    private async Task<Payment> FindAsync(Merchant merchant, string paymentId, CancellationToken cancellation) =>
        await store.FindAsync(merchant.MerchantId, paymentId, cancellation) ?? throw ApiException.PaymentNotFound();

    private async Task<ConnectorAccount> AccountOfAsync(Payment payment, CancellationToken cancellation) =>
        await merchants.FindConnectorAsync(payment.MerchantId, payment.ConnectorAccountId!, cancellation)
        ?? throw new InvalidOperationException($"The connector account of payment {payment.PaymentId} no longer exists");

    private static bool NeedsSync(IntentStatus status) => status is IntentStatus.Processing or IntentStatus.RequiresCapture or IntentStatus.RequiresCustomerAction;

    private static string TransactionOf(Payment payment) =>
        payment.ConnectorTransactionId ?? throw new InvalidOperationException($"Payment {payment.PaymentId} has no processor transaction");

    private static ApiException CannotBecause(string action, IntentStatus status, string advice = "") =>
        ApiException.PreconditionFailed($"You cannot {action} this payment because it has status {status.ToSnakeCase()}{advice}");

    private DateTime Now() => DateTime.SpecifyKind(clock.GetUtcNow().UtcDateTime, DateTimeKind.Unspecified);

    [LoggerMessage(LogLevel.Error, "The outcome of {Operation} for payment {PaymentId} is unknown. It stays in flight and needs a sync")]
    private partial void LogUnknownOutcome(Exception exception, PaymentOperation operation, string paymentId);

    [LoggerMessage(LogLevel.Critical, "The processor has a second transaction for payment {PaymentId}: {SecondTransactionId}, besides {TransactionId}. The customer may have been charged twice")]
    private partial void LogSecondTransaction(string paymentId, string transactionId, string secondTransactionId);

    [LoggerMessage(LogLevel.Error, "Payment {PaymentId} is unsettled and has no processor transaction. Unless its webhook arrives, search the processor for order_id {AttemptId}")]
    private partial void LogNoTransaction(string paymentId, string attemptId);

    [LoggerMessage(LogLevel.Critical, "The processor completed {Operation} for payment {PaymentId} with status {Status}, but the payment had changed and the result was not saved")]
    private partial void LogLostUpdate(PaymentOperation operation, string paymentId, string status);
}
