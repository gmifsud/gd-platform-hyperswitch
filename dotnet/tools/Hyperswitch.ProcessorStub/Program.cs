// A local stand-in for the subset of Stripe's PaymentIntents and Refunds API that the first slice uses.
// Both routers are pointed at it, so its request log shows what each one asked the processor to do.
using System.Collections.Concurrent;
using System.Text.Json.Nodes;

var app = WebApplication.CreateSlimBuilder(args).Build();
var intents = new ConcurrentDictionary<string, Intent>();
var refunds = new ConcurrentDictionary<string, JsonObject>();
var log = new ConcurrentQueue<JsonObject>();
var told = new ConcurrentQueue<JsonObject>();
var sequence = 0;

// A refund of this amount goes through, but the connection drops before the answer.
const long LostAnswerRefundAmount = 777;

string NewId(string prefix) => $"{prefix}_stub{Interlocked.Increment(ref sequence):D8}";

// The Rust router will not start unless Superposition, its configuration service, lists its experiments.
// Its file fallback covers configuration only. An empty list means no experiments, and leaving /config
// unanswered makes the router use its seed file.
app.MapPost("/superposition/experiment-config", (HttpResponse response) =>
{
    response.Headers.LastModified = "2026-01-01T00:00:00Z";
    return Results.Json(new JsonObject { ["experiments"] = new JsonArray(), ["experiment_groups"] = new JsonArray() });
});

app.MapPost("/v1/customers", async (HttpRequest request) =>
{
    await Record(request);
    return Results.Json(new JsonObject { ["id"] = NewId("cus"), ["object"] = "customer" });
});

app.MapPost("/v1/payment_intents", async (HttpRequest request) =>
{
    var form = await Record(request);
    var amount = long.Parse(form["amount"]!);
    var card = form["payment_method_data[card][number]"].ToString();
    var intent = new Intent(NewId("pi"), amount, form["currency"].ToString().ToLowerInvariant(), NewId("ch"), form["metadata[order_id]"]);

    if (Cards.DelayFor(card) is { } delay) await Task.Delay(delay);

    if (Cards.DeclineFor(card) is { } decline)
    {
        intent.Status = "requires_payment_method";
        intents[intent.Id] = intent;
        return Results.Json(new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["charge"] = intent.ChargeId,
                ["code"] = "card_declined",
                ["decline_code"] = decline.Code,
                ["doc_url"] = "https://stripe.com/docs/error-codes/card-declined",
                ["message"] = decline.Message,
                ["payment_intent"] = intent.ToJson(),
                ["type"] = "card_error",
            },
        }, statusCode: 402);
    }

    var manual = form["capture_method"] == "manual";
    intent.Status = manual ? "requires_capture" : "succeeded";
    intent.Capturable = manual ? amount : 0;
    intent.Received = manual ? 0 : amount;
    intents[intent.Id] = intent;
    if (card == Cards.LostAnswer) request.HttpContext.Abort();
    return Results.Json(intent.ToJson());
});

app.MapGet("/v1/payment_intents/{id}", async (string id, HttpRequest request) =>
{
    await Record(request);
    return intents.TryGetValue(id, out var intent) ? Results.Json(intent.ToJson()) : Missing("payment_intent", id);
});

app.MapPost("/v1/payment_intents/{id}/capture", async (string id, HttpRequest request) =>
{
    var form = await Record(request);
    if (!intents.TryGetValue(id, out var intent)) return Missing("payment_intent", id);
    lock (intent)
    {
        if (intent.Status != "requires_capture") return Unexpected($"This PaymentIntent could not be captured because it has a status of {intent.Status}.");
        intent.Received = long.TryParse(form["amount_to_capture"], out var requested) ? requested : intent.Amount;
        intent.Capturable = 0;
        intent.Status = "succeeded";
        return Results.Json(intent.ToJson());
    }
});

app.MapPost("/v1/payment_intents/{id}/cancel", async (string id, HttpRequest request) =>
{
    await Record(request);
    if (!intents.TryGetValue(id, out var intent)) return Missing("payment_intent", id);
    lock (intent)
    {
        if (intent.Status != "requires_capture") return Unexpected($"You cannot cancel this PaymentIntent because it has a status of {intent.Status}.");
        intent.Capturable = 0;
        intent.Status = "canceled";
        return Results.Json(intent.ToJson());
    }
});

app.MapPost("/v1/refunds", async (HttpRequest request) =>
{
    var form = await Record(request);
    var paymentId = form["payment_intent"].ToString();
    if (!intents.TryGetValue(paymentId, out var intent)) return Missing("payment_intent", paymentId);
    lock (intent)
    {
        var amount = long.TryParse(form["amount"], out var requested) ? requested : intent.Received - intent.Refunded;
        if (amount > intent.Received - intent.Refunded) return Unexpected("Refund amount is greater than unrefunded amount on charge.");
        intent.Refunded += amount;
        var refund = new JsonObject
        {
            ["id"] = NewId("re"),
            ["object"] = "refund",
            ["amount"] = amount,
            ["charge"] = intent.ChargeId,
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["currency"] = intent.Currency,
            ["metadata"] = new JsonObject { ["order_id"] = form["metadata[order_id]"].ToString(), ["is_refund_id_as_reference"] = "true" },
            ["payment_intent"] = intent.Id,
            ["status"] = "succeeded",
        };
        refunds[refund["id"]!.ToString()] = refund;
        if (amount == LostAnswerRefundAmount) request.HttpContext.Abort();
        return Results.Json(refund);
    }
});

app.MapGet("/v1/refunds/{id}", async (string id, HttpRequest request) =>
{
    await Record(request);
    return refunds.TryGetValue(id, out var refund) ? Results.Json(refund) : Missing("refund", id);
});

// What Stripe would put in data.object of an event, found by the reference that the router sent along.
app.MapGet("/_object/{reference}", (string reference) =>
    refunds.Values.FirstOrDefault(refund => refund["metadata"]!["order_id"]!.ToString() == reference) is { } refund ? Results.Json(refund)
    : intents.Values.FirstOrDefault(intent => intent.OrderId == reference) is { } intent ? Results.Json(intent.ToJson())
    : Results.NotFound());

// A refund that the bank sent back after it had succeeded.
app.MapPost("/_fail-refund/{reference}", (string reference) =>
{
    refunds.Values.First(refund => refund["metadata"]!["order_id"]!.ToString() == reference)["status"] = "failed";
    return Results.Ok();
});

app.MapGet("/_log", () => Results.Json(new JsonArray(log.Select(entry => entry.DeepClone()).ToArray())));
app.MapPost("/_reset", () => { log.Clear(); told.Clear(); return Results.Ok(); });

// Stands in for the merchant's own server. The first call for each event fails if the address says so, to show that it is sent again.
app.MapPost("/_merchant/{mode}", async (string mode, HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    var body = await reader.ReadToEndAsync();
    told.Enqueue(new JsonObject
    {
        ["body"] = body,
        ["signature"] = request.Headers["x-webhook-signature-512"].ToString(),
        ["headers"] = new JsonArray(request.Headers.Select(header => header.Key.ToLowerInvariant()).Order(StringComparer.Ordinal).Select(name => (JsonNode)name).ToArray()),
    });
    string Event(string message) => JsonNode.Parse(message)!["event_id"]!.ToString();
    var isFirst = told.Count(call => Event(call["body"]!.ToString()) == Event(body)) == 1;
    return mode == "fail-once" && isFirst ? Results.StatusCode(500) : Results.Ok();
});
app.MapGet("/_told", () => Results.Json(new JsonArray(told.Select(entry => entry.DeepClone()).ToArray())));

app.MapFallback(async (HttpRequest request) =>
{
    await Record(request);
    return Results.Json(new JsonObject { ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["message"] = $"Unrecognized request URL ({request.Method}: {request.Path})." } }, statusCode: 404);
});

app.Run();

async Task<IFormCollection> Record(HttpRequest request)
{
    var form = request.HasFormContentType ? await request.ReadFormAsync() : FormCollection.Empty;
    var fields = new JsonObject();
    foreach (var (key, value) in form.OrderBy(pair => pair.Key, StringComparer.Ordinal)) fields[key] = value.ToString();
    log.Enqueue(new JsonObject { ["method"] = request.Method, ["path"] = request.Path.ToString(), ["form"] = fields });
    return form;
}

static IResult Missing(string kind, string id) => Results.Json(new JsonObject
{
    ["error"] = new JsonObject { ["code"] = "resource_missing", ["message"] = $"No such {kind}: '{id}'", ["type"] = "invalid_request_error" },
}, statusCode: 404);

static IResult Unexpected(string message) => Results.Json(new JsonObject
{
    ["error"] = new JsonObject { ["code"] = "payment_intent_unexpected_state", ["message"] = message, ["type"] = "invalid_request_error" },
}, statusCode: 400);

static class Cards
{
    /// <summary>Answers after the caller has given up, although the charge goes through.</summary>
    private const string SlowSuccess = "4000000000000077";

    /// <summary>The charge goes through, but the connection drops before the answer.</summary>
    public const string LostAnswer = "4000000000003220";

    public static TimeSpan? DelayFor(string card) => card == SlowSuccess ? TimeSpan.FromSeconds(5) : null;

    public static (string Code, string Message)? DeclineFor(string card) => card switch
    {
        "4000000000000002" => ("generic_decline", "Your card was declined."),
        "4000000000009995" => ("insufficient_funds", "Your card has insufficient funds."),
        _ => null,
    };
}

sealed class Intent(string id, long amount, string currency, string chargeId, string? orderId)
{
    public string Id => id;
    public long Amount => amount;
    public string Currency => currency;
    public string ChargeId => chargeId;
    public string? OrderId => orderId;
    public string Status { get; set; } = "requires_payment_method";
    public long Capturable { get; set; }
    public long Received { get; set; }
    public long Refunded { get; set; }

    public JsonObject ToJson() => new()
    {
        ["id"] = id,
        ["object"] = "payment_intent",
        ["amount"] = amount,
        ["amount_capturable"] = Capturable,
        ["amount_received"] = Received,
        ["client_secret"] = $"{id}_secret_stub",
        ["created"] = 1767225600,
        ["currency"] = currency,
        ["customer"] = null,
        ["description"] = null,
        ["last_payment_error"] = null,
        ["latest_charge"] = chargeId,
        ["metadata"] = new JsonObject { ["order_id"] = orderId },
        ["next_action"] = null,
        ["payment_method"] = "pm_stub",
        ["status"] = Status,
    };
}
