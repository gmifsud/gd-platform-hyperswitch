using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

/// <summary>
/// Passes the routers' calls on to a real Stripe test account, so the stub only records them and drops the answers that a scenario
/// wants lost. Stripe refuses raw card numbers unless the account is approved for them, so each test card is replaced by Stripe's
/// token for it. Nothing else in a request changes.
/// </summary>
sealed class StripeTestAccount(Uri address)
{
    private static readonly string[] HopByHop = ["Host", "Connection", "Content-Length", "Content-Type", "Transfer-Encoding", "Accept-Encoding"];
    private static readonly string[] CardFields = ["number", "exp_month", "exp_year", "cvc"];
    private static readonly TimeSpan EventWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefundWait = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = new() { BaseAddress = address };
    private readonly ConcurrentDictionary<string, string> _pathOf = new();

    /// <summary>Set where nothing adds the key on the way out. Otherwise the caller's own header is passed on.</summary>
    private readonly string _key = Environment.GetEnvironmentVariable("STRIPE_TEST_KEY") ?? "";

    /// <summary>These scenarios charge cards, so they must never reach an account in live mode.</summary>
    public async Task RequireTestModeAsync()
    {
        var balance = await GetAsync("/v1/balance");
        if (balance["livemode"] is not JsonValue mode || mode.GetValue<bool>()) throw new InvalidOperationException($"Not a Stripe account in test mode: {balance.ToJsonString()}");
    }

    public async Task ForwardAsync(HttpRequest request, IFormCollection form)
    {
        using var outgoing = new HttpRequestMessage(new HttpMethod(request.Method), request.Path + request.QueryString.Value);
        foreach (var (name, value) in request.Headers)
            if (!HopByHop.Contains(name, StringComparer.OrdinalIgnoreCase)) outgoing.Headers.TryAddWithoutValidation(name, value.ToArray());
        if (_key.Length > 0) outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        if (request.Method != HttpMethods.Get) outgoing.Content = new FormUrlEncodedContent(WithToken(form));

        using var answer = await _http.SendAsync(outgoing);
        var text = await answer.Content.ReadAsStringAsync();
        Remember(JsonNode.Parse(text));
        if (IsLost(request, form)) { request.HttpContext.Abort(); return; }

        request.HttpContext.Response.StatusCode = (int)answer.StatusCode;
        request.HttpContext.Response.ContentType = "application/json";
        await request.HttpContext.Response.WriteAsync(text);
    }

    /// <summary>The object from Stripe's own event if it raised one, else the object as it is now.</summary>
    public async Task<JsonNode?> FindAsync(string reference, string type)
    {
        if (!_pathOf.TryGetValue(reference, out var path)) return null;
        var id = path[(path.LastIndexOf('/') + 1)..];
        // A refund raises this event more than once, and the list can lag behind the refund itself.
        var status = path.StartsWith("/v1/refunds/") ? (await GetAsync(path))["status"]!.ToString() : null;
        for (var until = DateTime.UtcNow + EventWait; DateTime.UtcNow < until; await Task.Delay(500))
        {
            var events = await GetAsync($"/v1/events?type={type}&limit=50");
            if (events["data"]!.AsArray().Select(happened => happened!["data"]!["object"]!).FirstOrDefault(subject => subject["id"]!.ToString() == id && (status is null || subject["status"]!.ToString() == status)) is { } subject) return subject;
        }
        Console.WriteLine($"Stripe raised no {type} for {id}, so the object is sent as it is now");
        return await GetAsync(path);
    }

    /// <summary>The refund was made on a card whose refunds fail by themselves after a while.</summary>
    public async Task WaitForFailureAsync(string reference)
    {
        for (var until = DateTime.UtcNow + RefundWait; DateTime.UtcNow < until; await Task.Delay(500))
            if ((await GetAsync(_pathOf[reference]))["status"]!.ToString() == "failed") return;
        throw new TimeoutException($"The refund {reference} did not fail");
    }

    private async Task<JsonNode> GetAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key.Length > 0 ? _key : "added-by-the-proxy");
        using var answer = await _http.SendAsync(request);
        return JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
    }

    private void Remember(JsonNode? answer)
    {
        var subject = answer?["error"]?["payment_intent"] ?? answer;
        if (subject?["metadata"]?["order_id"]?.ToString() is { Length: > 0 } reference)
            _pathOf[reference] = $"/v1/{(subject["object"]!.ToString() == "refund" ? "refunds" : "payment_intents")}/{subject["id"]}";
    }

    private static bool IsLost(HttpRequest request, IFormCollection form) =>
        form["payment_method_data[card][number]"] == Cards.LostAnswer || (request.Path == "/v1/refunds" && form["amount"] == Cards.LostAnswerRefundAmount.ToString());

    private static IEnumerable<KeyValuePair<string, string>> WithToken(IFormCollection form)
    {
        var token = Cards.TokenFor(form["payment_method_data[card][number]"].ToString());
        foreach (var (name, value) in form)
            if (token is null || !CardFields.Any(field => name == $"payment_method_data[card][{field}]")) yield return new(name, value.ToString());
        if (token is not null) yield return new("payment_method_data[card][token]", token);
    }
}
