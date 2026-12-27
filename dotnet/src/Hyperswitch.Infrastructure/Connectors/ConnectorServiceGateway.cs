using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Types;
using Metadata = Grpc.Core.Metadata;
using CaptureMethod = Hyperswitch.Domain.CaptureMethod;
using RefundStatus = Hyperswitch.Domain.RefundStatus;

namespace Hyperswitch.Infrastructure.Connectors;

/// <summary>Reaches payment processors through Juspay's connector service, the same gRPC service the Rust router uses.</summary>
public sealed class ConnectorServiceGateway(CallInvoker channel, RouterOptions options) : IConnectorGateway
{
    private readonly Types.PaymentService.PaymentServiceClient _payments = new(channel);
    private readonly Types.RefundService.RefundServiceClient _refunds = new(channel);
    private readonly CustomerService.CustomerServiceClient _customers = new(channel);
    private readonly EventService.EventServiceClient _events = new(channel);

    public async Task<string?> CreateCustomerAsync(ConnectorAccount account, string referenceId, CancellationToken cancellation)
    {
        var request = new CustomerServiceCreateRequest { Address = new PaymentAddress(), TestMode = account.TestMode };
        try
        {
            var response = await CallAsync("create customer", account, referenceId, call => _customers.CreateAsync(request, call), cancellation);
            return Text(response.ConnectorCustomerId);
        }
        catch (ConnectorOutcomeUnknownException exception) when (exception.InnerException is RpcException { StatusCode: StatusCode.Unavailable })
        {
            // Nothing was charged yet, so stop here. Going on would leave the payment waiting for an outcome that never comes.
            throw ApiException.ProcessorUnreachable();
        }
        catch (ConnectorOutcomeUnknownException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<PaymentOutcome> AuthorizeAsync(ConnectorAccount account, AuthorizeCommand command, CancellationToken cancellation)
    {
        var request = new PaymentServiceAuthorizeRequest
        {
            MerchantTransactionId = command.ReferenceId,
            Amount = Amount(command.Amount, command.Currency),
            CaptureMethod = Convert(command.CaptureMethod),
            AuthType = AuthenticationType.NoThreeDs,
            EnrolledFor3Ds = false,
            RequestIncrementalAuthorization = false,
            Address = new PaymentAddress(),
            Customer = new Customer(),
            TestMode = account.TestMode,
            // Without one, the connector service sends the processor a default address on another company's site.
            ReturnUrl = new Uri(options.PublicUrl, $"payments/{command.PaymentId}/{account.MerchantId}/redirect/response/{account.ConnectorName}").ToString(),
            PaymentMethod = new PaymentMethod
            {
                Card = new CardDetails
                {
                    CardNumber = new CardNumberType { Value = command.Card.Number },
                    CardExpMonth = Secret(command.Card.ExpiryMonth),
                    CardExpYear = Secret(command.Card.ExpiryYear),
                    CardCvc = Secret(command.Card.Cvc),
                },
            },
        };
        if (command.CustomerId is { } customer) request.Customer.ConnectorCustomerId = customer;
        if (command.Card.HolderName is { } holder)
        {
            request.PaymentMethod.Card.CardHolderName = Secret(holder);
            request.Address.BillingAddress = new Address { FirstName = Secret(holder) };
        }
        if (command.Description is { } description) request.Description = description;
        if (command.Metadata is { } metadata) request.Metadata = Secret(metadata);

        var response = await CallAsync("authorise", account, command.ReferenceId, call => _payments.AuthorizeAsync(request, call), cancellation);
        return new PaymentOutcome(Convert(response.Status), Text(response.ConnectorTransactionId), response.HasCapturedAmount ? response.CapturedAmount : null, Convert(response.Error), (int)response.StatusCode,
            Details(response.NetworkTransactionId, response.ConnectorResponse));
    }

    public async Task<PaymentOutcome> CaptureAsync(ConnectorAccount account, CaptureCommand command, CancellationToken cancellation)
    {
        var response = await CallAsync("capture", account, command.ReferenceId, call => _payments.CaptureAsync(new PaymentServiceCaptureRequest
        {
            MerchantCaptureId = command.ReferenceId,
            ConnectorTransactionId = command.TransactionId,
            AmountToCapture = Amount(command.AmountToCapture, command.Currency),
            CaptureMethod = Convert(command.CaptureMethod),
            TestMode = account.TestMode,
        }, call), cancellation);
        return new PaymentOutcome(Convert(response.Status), Text(response.ConnectorTransactionId), response.HasCapturedAmount ? response.CapturedAmount : null, Convert(response.Error), (int)response.StatusCode,
            Details(null, response.ConnectorResponse));
    }

    public async Task<PaymentOutcome> VoidAsync(ConnectorAccount account, VoidCommand command, CancellationToken cancellation)
    {
        var request = new PaymentServiceVoidRequest
        {
            MerchantVoidId = command.ReferenceId,
            ConnectorTransactionId = command.TransactionId,
            Amount = Amount(command.Amount, command.Currency),
            TestMode = account.TestMode,
        };
        if (command.Reason is { } reason) request.CancellationReason = reason;

        var response = await CallAsync("void", account, command.ReferenceId, call => _payments.VoidAsync(request, call), cancellation);
        return new PaymentOutcome(Convert(response.Status), Text(response.ConnectorTransactionId), null, Convert(response.Error), (int)response.StatusCode);
    }

    public async Task<PaymentOutcome> SyncAsync(ConnectorAccount account, SyncCommand command, CancellationToken cancellation)
    {
        var response = await CallAsync("sync", account, command.ReferenceId, call => _payments.GetAsync(new PaymentServiceGetRequest
        {
            MerchantTransactionId = command.ReferenceId,
            ConnectorTransactionId = command.TransactionId,
            Amount = Amount(command.Amount, command.Currency),
            CaptureMethod = Convert(command.CaptureMethod),
            TestMode = account.TestMode,
        }, call), cancellation);
        return new PaymentOutcome(Convert(response.Status), Text(response.ConnectorTransactionId), response.HasCapturedAmount ? response.CapturedAmount : null, Convert(response.Error), (int)response.StatusCode,
            Details(response.NetworkTransactionId, response.ConnectorResponse));
    }

    public async Task<RefundOutcome> RefundAsync(ConnectorAccount account, RefundCommand command, CancellationToken cancellation)
    {
        var request = new PaymentServiceRefundRequest
        {
            MerchantRefundId = command.RefundId,
            ConnectorTransactionId = command.TransactionId,
            PaymentAmount = command.PaymentAmount,
            RefundAmount = Amount(command.RefundAmount, command.Currency),
            TestMode = account.TestMode,
        };
        if (command.Reason is { } reason) request.Reason = reason;

        var response = await CallAsync("refund", account, command.RefundId, call => _payments.RefundAsync(request, call), cancellation);
        return Convert(response);
    }

    public async Task<RefundOutcome> SyncRefundAsync(ConnectorAccount account, RefundSyncCommand command, CancellationToken cancellation)
    {
        var response = await CallAsync("refund sync", account, command.RefundId, call => _refunds.GetAsync(new RefundServiceGetRequest
        {
            MerchantRefundId = command.RefundId,
            ConnectorTransactionId = command.TransactionId,
            ConnectorRefundId = command.ConnectorRefundId,
            RefundAmount = Amount(command.RefundAmount, command.Currency),
            TestMode = account.TestMode,
        }, call), cancellation);
        return Convert(response);
    }

    public async Task<ProcessorEvent> ReadEventAsync(ConnectorAccount account, WebhookDelivery delivery, CancellationToken cancellation)
    {
        var details = new RequestDetails { Method = Types.HttpMethod.Post, Headers = { delivery.Headers }, Body = ByteString.CopyFrom(delivery.Body) };
        try
        {
            var handled = await CallAsync("verify event", account, account.Id, call => _events.HandleEventAsync(new EventServiceHandleRequest
            {
                RequestDetails = details,
                WebhookSecrets = new WebhookSecrets { Secret = account.WebhookSecret ?? "" },
            }, call), cancellation);
            var verified = handled.SourceVerified && !string.IsNullOrEmpty(account.WebhookSecret);

            // Only this call gives the router's own reference, and only the one above gives the processor's id of a refund.
            var parsed = await CallAsync("read event", account, account.Id, call => _events.ParseEventAsync(new EventServiceParseRequest { RequestDetails = details }, call), cancellation);
            var type = handled.EventType.ToString();
            return (SubjectOf(handled.EventType), parsed.Reference?.ResourceCase) switch
            {
                (EventSubject.Payment, EventReference.ResourceOneofCase.Payment) =>
                    new(EventSubject.Payment, type, Text(parsed.Reference.Payment.MerchantTransactionId), Text(parsed.Reference.Payment.ConnectorTransactionId), null, verified),
                (EventSubject.Refund, EventReference.ResourceOneofCase.Refund) =>
                    new(EventSubject.Refund, type, Text(parsed.Reference.Refund.MerchantRefundId), Text(parsed.Reference.Refund.ConnectorTransactionId), Text(handled.EventContent?.RefundsResponse?.ConnectorRefundId ?? ""), verified),
                (EventSubject.None, _) => new(EventSubject.None, type, null, null, null, verified),
                _ => new(EventSubject.Unsupported, type, null, null, null, verified),
            };
        }
        catch (ConnectorOutcomeUnknownException exception)
        {
            // The service answers any event it cannot decode with one of several codes, so only the codes for not answering at all are told apart.
            throw exception.InnerException is RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Cancelled }
                ? ApiException.WebhookNotRead()
                : ApiException.WebhookUnreadable();
        }
    }

    private static EventSubject SubjectOf(WebhookEventType type) => type switch
    {
        WebhookEventType.Unspecified => EventSubject.None,
        WebhookEventType.PaymentIntentFailure
            or WebhookEventType.PaymentIntentSuccess
            or WebhookEventType.PaymentIntentProcessing
            or WebhookEventType.PaymentIntentCancelled
            or WebhookEventType.PaymentIntentCancelFailure
            or WebhookEventType.PaymentIntentAuthorizationSuccess
            or WebhookEventType.PaymentIntentAuthorizationFailure
            or WebhookEventType.PaymentIntentCaptureSuccess
            or WebhookEventType.PaymentIntentCaptureFailure
            or WebhookEventType.PaymentIntentExpired
            or WebhookEventType.PaymentActionRequired => EventSubject.Payment,
        WebhookEventType.WebhookRefundFailure
            or WebhookEventType.WebhookRefundSuccess
            or WebhookEventType.WebhookRefundProcessing
            or WebhookEventType.WebhookRefundReview => EventSubject.Refund,
        _ => EventSubject.Unsupported,
    };

    private async Task<T> CallAsync<T>(string operation, ConnectorAccount account, string reference, Func<CallOptions, AsyncUnaryCall<T>> call, CancellationToken cancellation)
    {
        var headers = Headers(account, reference);
        try
        {
            return await call(new CallOptions(headers, DateTime.UtcNow + options.ConnectorTimeout, cancellation));
        }
        catch (RpcException exception)
        {
            throw new ConnectorOutcomeUnknownException(operation, exception);
        }
    }

    private Metadata Headers(ConnectorAccount account, string reference) => new()
    {
        { "x-connector", account.ConnectorName },
        { "x-connector-config", ConnectorConfig(account) },
        { "x-merchant-id", account.MerchantId },
        { "x-tenant-id", options.TenantId },
        { "x-request-id", Guid.CreateVersion7().ToString() },
        { "x-reference-id", reference },
    };

    /// <summary>Shape of <c>ConnectorSpecificConfig</c>, crates/router/src/core/unified_connector_service/connector_config.rs.</summary>
    private static string ConnectorConfig(ConnectorAccount account)
    {
        var credentials = JsonNode.Parse(account.Credentials)!;
        return (account.ConnectorName, credentials["auth_type"]?.ToString()) switch
        {
            ("stripe", "HeaderKey") => new JsonObject
            {
                ["config"] = new JsonObject { ["Stripe"] = new JsonObject { ["api_key"] = credentials["api_key"]!.ToString() } },
            }.ToJsonString(),
            _ => throw ApiException.NotSupported($"The connector {account.ConnectorName}"),
        };
    }

    private static Money Amount(long minorUnits, string currency) => new() { MinorAmount = minorUnits, Currency = Enum.Parse<Currency>(currency, ignoreCase: true) };
    private static SecretString Secret(string value) => new() { Value = value };
    private static string? Text(string value) => value.Length == 0 ? null : value;

    private static Types.CaptureMethod Convert(CaptureMethod method) => method switch
    {
        CaptureMethod.Automatic => Types.CaptureMethod.Automatic,
        CaptureMethod.Manual => Types.CaptureMethod.Manual,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
    };

    private static AttemptStatus? Convert(PaymentStatus status) => status switch
    {
        PaymentStatus.Unspecified => null,
        PaymentStatus.Conflicted => AttemptStatus.IntegrityFailure,
#pragma warning disable CS0612 // Deprecated in the contract, but still a value the service can send.
        PaymentStatus.VoidedPostCapture => AttemptStatus.VoidedPostCharge,
#pragma warning restore CS0612
        _ => Enum.Parse<AttemptStatus>(status.ToString()),
    };

    private static RefundOutcome Convert(RefundResponse response) => new(response.Status switch
    {
        Types.RefundStatus.RefundFailure => RefundStatus.Failure,
        Types.RefundStatus.RefundManualReview => RefundStatus.ManualReview,
        Types.RefundStatus.RefundPending => RefundStatus.Pending,
        Types.RefundStatus.RefundSuccess => RefundStatus.Success,
        Types.RefundStatus.RefundTransactionFailure => RefundStatus.TransactionFailure,
        _ => null,
    }, Text(response.ConnectorRefundId), Convert(response.Error), (int)response.StatusCode);

    private static ChargeDetails Details(string? networkTransactionId, ConnectorResponseData? data) => new(
        Text(networkTransactionId ?? ""),
        data?.AdditionalPaymentMethodData?.Card is { HasPaymentChecks: true } card ? card.PaymentChecks.ToStringUtf8() : null,
        data?.ExtendedAuthorizationResponseData is { HasExtendedAuthenticationApplied: true } extended ? extended.ExtendedAuthenticationApplied : null,
        data is { HasIsOvercaptureEnabled: true } ? data.IsOvercaptureEnabled : null);

    private static ConnectorFailure? Convert(ErrorInfo? error)
    {
        if (error?.ConnectorDetails is not { } details) return null;
        var issuer = error.IssuerDetails;
        return new ConnectorFailure(
            details.Code, details.Message, details.HasReason ? details.Reason : null,
            issuer?.NetworkDetails is { HasDeclineCode: true } declined ? declined.DeclineCode : null,
            issuer is { HasMessage: true } ? issuer.Message : null,
            issuer?.NetworkDetails is { HasAdviceCode: true } network ? network.AdviceCode : null);
    }
}
