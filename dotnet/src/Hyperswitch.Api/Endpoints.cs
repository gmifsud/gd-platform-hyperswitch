using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;

namespace Hyperswitch.Api;

public static class Endpoints
{
    public static void MapPayments(this IEndpointRouteBuilder app)
    {
        app.MapPost("/payments", Handle(async (context, merchant) =>
        {
            var body = await ReadAsync(context, RequestJson.Default.CreatePaymentBody);
            var command = body.ToCommand(Services<TimeProvider>(context).GetUtcNow());
            return Payment(await Services<PaymentService>(context).CreateAsync(merchant, command, context.RequestAborted), merchant);
        }));
        app.MapGet("/payments/{id}", Handle(async (context, merchant) =>
            Payment(await Services<PaymentService>(context).RetrieveAsync(merchant, Id(context), ForceSync(context), context.RequestAborted), merchant)));
        app.MapPost("/payments/{id}/confirm", Handle(async (context, merchant) =>
        {
            var body = await ReadAsync(context, RequestJson.Default.ConfirmBody);
            var confirmation = body.ToConfirmation(Services<TimeProvider>(context).GetUtcNow());
            return Payment(await Services<PaymentService>(context).ConfirmAsync(merchant, Id(context), confirmation, context.RequestAborted), merchant);
        }));
        app.MapPost("/payments/{id}/capture", Handle(async (context, merchant) =>
        {
            var body = await ReadAsync(context, RequestJson.Default.CaptureBody);
            return Payment(await Services<PaymentService>(context).CaptureAsync(merchant, Id(context), body.ToAmount(), context.RequestAborted), merchant);
        }));
        app.MapPost("/payments/{id}/cancel", Handle(async (context, merchant) =>
        {
            var body = await ReadAsync(context, RequestJson.Default.CancelBody);
            return Payment(await Services<PaymentService>(context).CancelAsync(merchant, Id(context), body.ToReason(), context.RequestAborted), merchant);
        }));
    }

    public static void MapRefunds(this IEndpointRouteBuilder app)
    {
        app.MapPost("/refunds", Handle(async (context, merchant) =>
        {
            var body = await ReadAsync(context, RequestJson.Default.RefundBody);
            var refund = await Services<RefundService>(context).CreateAsync(merchant, body.ToCommand(), context.RequestAborted);
            return json => ResponseJson.Write(json, refund);
        }));
        app.MapGet("/refunds/{id}", Handle(async (context, merchant) =>
        {
            var refund = await Services<RefundService>(context).RetrieveAsync(merchant, Id(context), ForceSync(context), context.RequestAborted);
            return json => ResponseJson.Write(json, refund);
        }));
    }

    /// <summary>Called by processors, which prove who they are with a signature instead of an API key.</summary>
    public static void MapWebhooks(this IEndpointRouteBuilder app) =>
        app.MapPost("/webhooks/{merchant}/{connector}", Guard(async context =>
        {
            var headers = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString());
            using var body = new MemoryStream();
            await ReadAsync(() => context.Request.Body.CopyToAsync(body, context.RequestAborted));

            var route = context.Request.RouteValues;
            await Services<WebhookService>(context).HandleAsync((string)route["merchant"]!, (string)route["connector"]!, new WebhookDelivery(headers, body.ToArray()), context.RequestAborted);
        }));

    /// <summary>Authenticates the merchant and writes the result.</summary>
    private static RequestDelegate Handle(Func<HttpContext, Merchant, Task<Action<Utf8JsonWriter>>> run) => Guard(async context =>
    {
        var apiKey = context.Request.Headers["api-key"].ToString().Trim();
        var merchant = apiKey.Length == 0 ? null : await Services<IMerchantDirectory>(context).FindByApiKeyAsync(apiKey, context.RequestAborted);
        await WriteAsync(context, 200, await run(context, merchant ?? throw ApiException.Unauthorized()));
    });

    /// <summary>Turns every error into the router's error format.</summary>
    private static RequestDelegate Guard(Func<HttpContext, Task> run) => async context =>
    {
        try
        {
            await run(context);
        }
        catch (ApiException error)
        {
            await WriteAsync(context, error.Status, json => ResponseJson.Write(json, error));
        }
        catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
        {
            Services<ILoggerFactory>(context).CreateLogger(typeof(Endpoints)).LogError(exception, "Unhandled error in {Method} {Path}", context.Request.Method, context.Request.Path);
            var error = ApiException.Internal();
            await WriteAsync(context, error.Status, json => ResponseJson.Write(json, error));
        }
    };

    private static async Task<T> ReadAsync<T>(HttpContext context, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            T? body = null;
            await ReadAsync(async () => body = await JsonSerializer.DeserializeAsync(context.Request.Body, type, context.RequestAborted));
            return body ?? throw ApiException.InvalidJson("expected an object");
        }
        catch (JsonException exception)
        {
            // The parser's message can quote the body, which can hold a card number, so only the place is reported.
            throw ApiException.InvalidJson($"invalid value at {exception.Path ?? "$"}");
        }
    }

    private static async Task ReadAsync(Func<Task> read)
    {
        try
        {
            await read();
        }
        catch (BadHttpRequestException exception)
        {
            throw new ApiException(exception.StatusCode, "invalid_request", "IR_06", "The request body could not be read");
        }
    }

    private static async Task WriteAsync(HttpContext context, int status, Action<Utf8JsonWriter> write)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await using (var json = new Utf8JsonWriter(context.Response.BodyWriter)) write(json);
        await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
    }

    private static Action<Utf8JsonWriter> Payment(Payment payment, Merchant merchant) => json => ResponseJson.Write(json, payment, merchant);
    private static string Id(HttpContext context) => (string)context.Request.RouteValues["id"]!;
    private static bool ForceSync(HttpContext context) => context.Request.Query["force_sync"] == "true";
    private static T Services<T>(HttpContext context) where T : notnull => context.RequestServices.GetRequiredService<T>();
}
