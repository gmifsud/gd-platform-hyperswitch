using System.Text.Json.Nodes;

namespace Hyperswitch.Parity;

/// <param name="Path">May contain {payment_id} and {refund_id}, filled from earlier steps.</param>
public sealed record Step(string Name, HttpMethod Method, string Path, JsonObject? Body = null, bool Authenticated = true)
{
    /// <summary>Set for an event from the processor. The body is built from the processor's own state when the step runs.</summary>
    public WebhookEvent? Event { get; init; }

    /// <summary>Sent to the processor stub instead of the router, as if done in the processor's dashboard.</summary>
    public bool AtProcessor { get; init; }
}

/// <param name="Reference">Which object the event is about: the id that the router gave the processor.</param>
public sealed record WebhookEvent(string Type, string Reference, string Secret);

public sealed record Scenario(string Name, params Step[] Steps);

public static class Scenarios
{
    private const string Visa = "4242424242424242";
    private const string Declined = "4000000000000002";
    private const string InsufficientFunds = "4000000000009995";
    private const string LostAnswer = "4000000000003220";
    /// <summary>At Stripe, a refund to this card succeeds and then fails.</summary>
    private const string RefundFails = "4000000000005126";
    private const long LostAnswerRefund = 777;
    private const string Attempt = "{payment_id}_1";

    /// <summary>One for each event that .NET can raise, and those where webhooks from the processor decide the status.</summary>
    public static readonly HashSet<string> ThatTellTheMerchant =
    [
        "automatic-capture", "manual-full-capture", "manual-partial-capture", "void", "void-before-confirm", "generic-decline",
        "partial-refunds-until-exhausted", "webhook-repeats-known-status", "webhook-captured-at-processor", "webhook-cancelled-at-processor",
        "webhook-refund-fails-later", "webhook-after-lost-authorisation", "webhook-after-lost-refund",
    ];

    public static readonly Scenario[] All =
    [
        new("automatic-capture",
            Create(Payment(confirm: true, card: Visa)),
            Get(), Get(forceSync: true)),

        new("create-then-confirm",
            Create(Payment(confirm: false)),
            Get(),
            Confirm(Card(Visa)),
            Get()),

        new("manual-full-capture",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Get(), Capture(null), Get(), Get(forceSync: true)),

        new("manual-partial-capture",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Capture(2500), Get(), Get(forceSync: true)),

        new("void",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Cancel("requested_by_customer"), Get(), Get(forceSync: true)),

        new("void-before-confirm",
            Create(Payment(confirm: false)),
            Cancel(null), Get()),

        new("generic-decline", Create(Payment(confirm: true, card: Declined)), Get()),
        new("insufficient-funds", Create(Payment(confirm: true, card: InsufficientFunds)), Get()),

        new("decline-then-retry",
            Create(Payment(confirm: false)),
            Confirm(Card(Declined)), Confirm(Card(Visa)), Get()),

        new("full-refund",
            Create(Payment(confirm: true, card: Visa)),
            Refund(null), GetRefund(), Get()),

        new("partial-refunds-until-exhausted",
            Create(Payment(confirm: true, card: Visa)),
            Refund(4000), Refund(2500), Refund(1), Get()),

        new("refund-after-partial-capture",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Capture(2500), Refund(2501), Refund(2500), Get()),

        new("invalid-transitions",
            Create(Payment(confirm: true, card: Visa)),
            Capture(null), Cancel(null), Confirm(Card(Visa)), Refund(0), Refund(6501)),

        new("invalid-manual-transitions",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Refund(100), Capture(0), Capture(6501), Confirm(Card(Visa)), Cancel(null), Capture(null), Cancel(null)),

        new("cancel-after-partial-capture",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Capture(2500), Cancel(null), Get()),

        new("confirm-without-card", Create(Payment(confirm: false)), Confirm(null)),

        new("missing-currency", Create(Without(Payment(confirm: false), "currency"))),
        new("missing-amount", Create(Without(Payment(confirm: false), "amount"))),

        new("unknown-currency", Create(With(Payment(confirm: false), "currency", "ABC"))),
        new("negative-amount", Create(With(Payment(confirm: false), "amount", -1))),
        new("invalid-card-number", Create(Payment(confirm: true, card: "4242424242424241"))),
        new("expired-card", Create(WithCard(Payment(confirm: true, card: Visa), "card_exp_year", "2020"))),

        new("unknown-resources",
            new("get-payment", HttpMethod.Get, "/payments/pay_does_not_exist"),
            new("get-refund", HttpMethod.Get, "/refunds/ref_does_not_exist"),
            new("refund-payment", HttpMethod.Post, "/refunds", new JsonObject { ["payment_id"] = "pay_does_not_exist", ["amount"] = 100 })),

        new("webhook-after-lost-authorisation",
            Create(WithId(Payment(confirm: true, card: LostAnswer))),
            Get(), Webhook("payment_intent.succeeded", Attempt), Get()),

        new("webhook-after-lost-manual-authorisation",
            Create(WithId(Payment(confirm: true, card: LostAnswer, capture: "manual"))),
            Webhook("payment_intent.amount_capturable_updated", Attempt), Get(), Capture(null), Get()),

        new("webhook-repeats-known-status",
            Create(Payment(confirm: true, card: Visa)),
            Webhook("payment_intent.succeeded", Attempt), Webhook("payment_intent.succeeded", Attempt), Get()),

        new("webhook-out-of-order",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            Capture(null), Webhook("payment_intent.amount_capturable_updated", Attempt), Get()),

        new("webhook-captured-at-processor",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            AtProcessor("capture"), Webhook("payment_intent.succeeded", Attempt), Get()),

        new("webhook-cancelled-at-processor",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            AtProcessor("cancel"), Webhook("payment_intent.canceled", Attempt), Get()),

        new("webhook-after-lost-refund",
            Create(Payment(confirm: true, card: Visa)),
            Refund(LostAnswerRefund, chooseId: true), Webhook("charge.refund.updated", "{refund_id}"), GetRefund(), Get()),

        new("webhook-refund-fails-later",
            Create(Payment(confirm: true, card: RefundFails)),
            Refund(4000), new("fail-refund", HttpMethod.Post, "/_fail-refund/{refund_id}") { AtProcessor = true },
            Webhook("charge.refund.updated", "{refund_id}"), GetRefund(), Get()),

        new("webhook-wrong-signature",
            Create(Payment(confirm: true, card: Visa, capture: "manual")),
            AtProcessor("capture"), Webhook("payment_intent.succeeded", Attempt, secret: "whsec_wrong"), Get()),

        new("webhook-ignored-type",
            Create(Payment(confirm: true, card: Visa)),
            Webhook("payment_intent.created", Attempt), Get()),

        new("webhook-unknown-resources",
            new("not-json", HttpMethod.Post, "/webhooks/{merchant_id}/{connector_account_id}", new JsonObject { ["hello"] = "world" }, Authenticated: false),
            new("unknown-merchant", HttpMethod.Post, "/webhooks/nobody/{connector_account_id}", new JsonObject(), Authenticated: false),
            new("unknown-connector", HttpMethod.Post, "/webhooks/{merchant_id}/mca_does_not_exist", new JsonObject(), Authenticated: false),
            Webhook("payment_intent.succeeded", "missing")),

        new("no-api-key", new Step("create", HttpMethod.Post, "/payments", Payment(confirm: false), Authenticated: false)),
    ];

    public static readonly Step CreateOnly = Create(Payment(confirm: false));
    public static readonly Step Charge = Create(Payment(confirm: true, card: Visa));

    private static JsonObject Payment(bool confirm, string? card = null, string capture = "automatic")
    {
        var body = new JsonObject
        {
            ["amount"] = 6500,
            ["currency"] = "USD",
            ["confirm"] = confirm,
            ["capture_method"] = capture,
            ["authentication_type"] = "no_three_ds",
            ["description"] = "Parity scenario",
            ["metadata"] = new JsonObject { ["order"] = "A-1" },
        };
        if (card is not null)
            foreach (var (key, value) in Card(card))
                body[key] = value?.DeepClone();
        return body;
    }

    private static JsonObject Card(string number) => new()
    {
        ["payment_method"] = "card",
        ["payment_method_type"] = "credit",
        ["payment_method_data"] = new JsonObject
        {
            ["card"] = new JsonObject
            {
                ["card_number"] = number,
                ["card_exp_month"] = "12",
                ["card_exp_year"] = "2035",
                ["card_holder_name"] = "Parity Tester",
                ["card_cvc"] = "123",
            },
        },
    };

    private static JsonObject Without(JsonObject body, string field)
    {
        body.Remove(field);
        return body;
    }

    private static JsonObject With(JsonObject body, string field, JsonNode value)
    {
        body[field] = value;
        return body;
    }

    /// <summary>The merchant chooses the id, so the payment can still be found when the router answers with an error.</summary>
    private static JsonObject WithId(JsonObject body) => With(body, "payment_id", "{new_payment_id}");

    private static JsonObject WithCard(JsonObject body, string field, string value)
    {
        body["payment_method_data"]!["card"]![field] = value;
        return body;
    }

    private static JsonObject Amount(string field, long? amount) =>
        amount is { } value ? new JsonObject { [field] = value } : new JsonObject();

    private static Step Create(JsonObject body) => new("create", HttpMethod.Post, "/payments", body);
    private static Step Confirm(JsonObject? body) => new("confirm", HttpMethod.Post, "/payments/{payment_id}/confirm", body ?? new JsonObject());
    private static Step Capture(long? amount) => new($"capture-{amount?.ToString() ?? "all"}", HttpMethod.Post, "/payments/{payment_id}/capture", Amount("amount_to_capture", amount));
    private static Step Cancel(string? reason) => new("cancel", HttpMethod.Post, "/payments/{payment_id}/cancel", reason is null ? new JsonObject() : new JsonObject { ["cancellation_reason"] = reason });
    private static Step Get(bool forceSync = false) => new(forceSync ? "sync" : "get", HttpMethod.Get, "/payments/{payment_id}" + (forceSync ? "?force_sync=true" : ""));
    private static Step Webhook(string type, string reference, string secret = Merchant.WebhookSecret) =>
        new(type, HttpMethod.Post, "/webhooks/{merchant_id}/{connector_account_id}", Authenticated: false) { Event = new(type, reference, secret) };
    private static Step AtProcessor(string action) =>
        new($"{action}-at-processor", HttpMethod.Post, $"/v1/payment_intents/{{connector_transaction_id}}/{action}") { AtProcessor = true };
    private static Step GetRefund() => new("get-refund", HttpMethod.Get, "/refunds/{refund_id}");

    private static Step Refund(long? amount, bool chooseId = false)
    {
        var body = Amount("amount", amount);
        body["payment_id"] = "{payment_id}";
        body["reason"] = "Customer returned product";
        if (chooseId) body["refund_id"] = "{new_refund_id}";
        return new($"refund-{amount?.ToString() ?? "all"}", HttpMethod.Post, "/refunds", body);
    }
}
