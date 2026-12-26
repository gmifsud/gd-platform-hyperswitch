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
            if (HandoverOf(context) is { } handover)
            {
                await RequireSupportAsync(context, merchant, command);
                handover.Closed = true;
            }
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

    /// <summary>The methods that Rust accepts.</summary>
    private static readonly string[] WebhookMethods = ["POST", "GET", "PUT"];

    /// <summary>Called by processors, which prove who they are with a signature instead of an API key.</summary>
    public static void MapWebhooks(this IEndpointRouteBuilder app) =>
        app.MapMethods("/webhooks/{merchant}/{connector}", WebhookMethods, Guard(async context =>
        {
            var route = context.Request.RouteValues;
            var (merchant, connector) = ((string)route["merchant"]!, (string)route["connector"]!);
            var handover = HandoverOf(context);
            if (handover is not null) handover.NamesNothingOwned = true;
            // Spares merchants that never used .NET from any of its checks.
            if (handover is not null && !await Services<IOwnership>(context).OwnsPaymentsOfAsync(merchant, context.RequestAborted)) throw ApiException.WebhookResourceNotFound();

            var headers = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString());
            using var body = new MemoryStream();
            await ReadAsync(() => context.Request.Body.CopyToAsync(body, context.RequestAborted));

            var service = Services<WebhookService>(context);
            var target = await service.FindAsync(merchant, connector, new WebhookDelivery(headers, body.ToArray()), context.RequestAborted);
            if (handover is not null)
            {
                if (target.Id is null) throw ApiException.NotSupported($"The event {target.Event.Type}");
                handover.Closed = true;
            }
            await service.ApplyAsync(target, context.RequestAborted);
        }));

    /// <summary>What .NET has no code for. It goes to the Rust router, unless it names something that .NET owns.</summary>
    public static void MapEverythingElse(this IEndpointRouteBuilder app)
    {
        var refuse = Guard(async context =>
        {
            HandoverOf(context)!.MerchantId = (await FindMerchantAsync(context))?.MerchantId;
            throw ApiException.NotSupported($"{context.Request.Method} {context.Request.Path}");
        });
        foreach (var root in new[] { "/payments", "/refunds", "/webhooks" }) app.Map(root + "/{**rest}", refuse);
    }

    /// <summary>
    /// A payment cannot change owner, so .NET only takes one that it can finish. One that is confirmed later could be confirmed
    /// in a way that .NET does not support, for example by the customer's browser.
    /// </summary>
    private static async Task RequireSupportAsync(HttpContext context, Merchant merchant, CreatePayment command)
    {
        if (command.PaymentId is { } id && RustRouter.ReservedIds.Contains(id)) throw ApiException.NotSupported($"The payment id {id}");
        if (command.Confirmation is null) throw ApiException.NotSupported("Creating a payment without confirming it");
        if (!await Services<IOwnership>(context).TakesNewPaymentsAsync(merchant.MerchantId, command.ProfileId, context.RequestAborted))
            throw ApiException.NotSupported("This merchant");
    }

    /// <summary>Authenticates the merchant and writes the result.</summary>
    private static RequestDelegate Handle(Func<HttpContext, Merchant, Task<Action<Utf8JsonWriter>>> run) => Guard(async context =>
    {
        var merchant = await FindMerchantAsync(context);
        if (HandoverOf(context) is { } handover)
        {
            handover.MerchantId = merchant?.MerchantId;
            handover.NamesNothingOwned = HttpMethods.IsPost(context.Request.Method) && context.Request.Path.Equals("/payments");
        }
        await WriteAsync(context, 200, await run(context, merchant ?? throw ApiException.Unauthorized()));
    });

    private static async Task<Merchant?> FindMerchantAsync(HttpContext context)
    {
        var apiKey = context.Request.Headers["api-key"].ToString().Trim();
        return apiKey.Length == 0 ? null : await Services<IMerchantDirectory>(context).FindByApiKeyAsync(apiKey, context.RequestAborted);
    }

    /// <summary>Turns every error into the router's error format, or passes the request to the Rust router if that is where it belongs.</summary>
    private static RequestDelegate Guard(Func<HttpContext, Task> run) => async context =>
    {
        try
        {
            if (context.RequestServices.GetService<RustRouter>() is not { } rust)
            {
                await run(context);
                return;
            }
            var handover = await KeepBodyAsync(context);
            ApiException refusal;
            try
            {
                await run(context);
                return;
            }
            catch (ApiException error)
            {
                refusal = error;
            }
            if (!await rust.MayTakeAsync(context, handover, refusal)) throw refusal;
            await rust.ForwardAsync(context, handover);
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

    private static async Task<Handover> KeepBodyAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await ReadAsync(() => context.Request.Body.CopyToAsync(body, context.RequestAborted));
        var handover = new Handover(body.ToArray());
        context.Request.Body = new MemoryStream(handover.Body);
        context.Features.Set(handover);
        return handover;
    }

    /// <summary>Null if there is no Rust router to pass requests to.</summary>
    private static Handover? HandoverOf(HttpContext context) => context.Features.Get<Handover>();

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

    private static Action<Utf8JsonWriter> Payment(Payment payment, Merchant merchant) => json => ResponseJson.Write(json, payment, merchant.PublishableKey);
    private static string Id(HttpContext context) => (string)context.Request.RouteValues["id"]!;
    private static bool ForceSync(HttpContext context) => context.Request.Query["force_sync"] == "true";
    private static T Services<T>(HttpContext context) where T : notnull => context.RequestServices.GetRequiredService<T>();
}
