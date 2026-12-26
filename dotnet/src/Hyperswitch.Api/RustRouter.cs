using System.Collections.Frozen;
using System.Net.Sockets;
using System.Text.Json;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Microsoft.Net.Http.Headers;

namespace Hyperswitch.Api;

/// <summary>
/// Passes to the Rust router what .NET does not take. A request may go there only if .NET has recorded nothing for it and
/// does not own any payment or refund that it names. Otherwise both routers could act on the same money.
/// </summary>
public sealed class RustRouter(HttpMessageInvoker http, Uri address, IOwnership ownership)
{
    private const string ForwardedFor = "X-Forwarded-For";

    /// <summary>Headers that belong to one connection. The client and the server write their own.</summary>
    private static readonly HashSet<string> ConnectionHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        HeaderNames.Connection, HeaderNames.KeepAlive, HeaderNames.TransferEncoding, HeaderNames.TE, HeaderNames.Trailer,
        HeaderNames.Upgrade, HeaderNames.ProxyConnection, HeaderNames.ContentLength, HeaderNames.Expect,
    };

    public async Task<bool> MayTakeAsync(HttpContext context, Handover handover, ApiException refusal)
    {
        // Any other server error leaves open what .NET has done.
        if (handover.Closed || refusal.Status is >= 500 and not 501) return false;
        return handover.NamesNothingOwned || !await ownership.OwnsAnyAsync(handover.MerchantId, NamesIn(context.Request.Path, handover.Body), context.RequestAborted);
    }

    /// <summary>Sends the request once and returns the answer as it is. It is never repeated, because it may move money.</summary>
    public async Task ForwardAsync(HttpContext context, Handover handover)
    {
        using var request = Copy(context, handover.Body);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, context.RequestAborted);
        }
        catch (HttpRequestException exception)
        {
            throw exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound }
                ? ApiException.RustUnreachable()
                : ApiException.RustOutcomeUnknown();
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
                if (!ConnectionHeaders.Contains(name)) context.Response.Headers.Append(name, values.ToArray());
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private HttpRequestMessage Copy(HttpContext context, byte[] body)
    {
        var source = context.Request;
        // The path that was checked is the one that is sent, not the raw text, which Rust could read differently.
        var request = new HttpRequestMessage(new HttpMethod(source.Method), new Uri(address, source.Path.ToUriComponent() + source.QueryString.ToUriComponent()));
        if (body.Length > 0) request.Content = new ByteArrayContent(body);

        foreach (var (name, values) in source.Headers)
        {
            if (ConnectionHeaders.Contains(name) || name.Equals(ForwardedFor, StringComparison.OrdinalIgnoreCase)) continue;
            if (!request.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values)) request.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
        }
        var callers = source.Headers[ForwardedFor].Append(context.Connection.RemoteIpAddress?.ToString()).Where(caller => !string.IsNullOrEmpty(caller));
        request.Headers.TryAddWithoutValidation(ForwardedFor, string.Join(", ", callers));
        return request;
    }

    /// <summary>Every id that Rust could take from the request.</summary>
    public static HashSet<string> NamesIn(PathString path, ReadOnlySpan<byte> body)
    {
        var names = new HashSet<string>();
        // /payments/{id}/..., /refunds/{id}/... and /payments/redirect/{id}/...
        var segments = (path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        // A merchant may call a refund "list". That must not close /refunds/list to everybody.
        if (segments.Length > 1 && !(segments[0] == "refunds" && ReservedIds.Contains(segments[1]))) names.Add(segments[1]);
        if (segments.Length > 2 && segments[1] == "redirect") names.Add(segments[2]);
        try
        {
            AddNames(names, body);
        }
        catch (JsonException)
        {
            // Rust cannot read it either, and refuses it.
        }
        return names;
    }

    private static void AddNames(HashSet<string> names, ReadOnlySpan<byte> body)
    {
        var json = new Utf8JsonReader(body);
        var resourceDepth = -1;
        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject && json.CurrentDepth == resourceDepth) resourceDepth = -1;
            if (json.TokenType != JsonTokenType.PropertyName) continue;

            // {"resource_id": {"PaymentIntentId": "pay_1"}}: the inner name says which kind of id it is.
            var namesResource = json.ValueTextEquals("payment_id") || json.ValueTextEquals("refund_id") || resourceDepth >= 0;
            var opensResource = json.ValueTextEquals("resource_id");
            json.Read();
            if (opensResource && json.TokenType == JsonTokenType.StartObject) resourceDepth = json.CurrentDepth;
            if ((namesResource || opensResource) && json.TokenType == JsonTokenType.String) AddWithPayment(names, json.GetString()!);
        }
    }

    /// <summary>An attempt's id is its payment's id and a number.</summary>
    private static void AddWithPayment(HashSet<string> names, string id)
    {
        names.Add(id);
        var end = id.LastIndexOf('_');
        if (end > 0 && id.AsSpan(end + 1).IndexOfAnyExceptInRange('0', '9') < 0) names.Add(id[..end]);
    }

    /// <summary>
    /// Words that Rust's addresses have in the place of a payment's id. .NET must not own a payment with such an id,
    /// or it would refuse these addresses to everybody. Source: crates/router/src/routes/app.rs.
    /// </summary>
    public static readonly FrozenSet<string> ReservedIds = new[]
    {
        "list", "platform", "profile", "advanced", "filter", "v2", "aggregate", "payment_link", "session_tokens", "sync", "redirect",
    }.ToFrozenSet();
}

/// <summary>What is needed to pass a request on after .NET has read it.</summary>
public sealed class Handover(byte[] body)
{
    public byte[] Body => body;
    public string? MerchantId { get; set; }

    /// <summary>For a create, whose id must be new or the database refuses it, and for a webhook, which is looked up by its event.</summary>
    public bool NamesNothingOwned { get; set; }

    /// <summary>Set before .NET records anything. From then on, only .NET may answer.</summary>
    public bool Closed { get; set; }
}
