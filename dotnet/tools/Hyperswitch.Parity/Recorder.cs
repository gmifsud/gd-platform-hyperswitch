using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace Hyperswitch.Parity;

public sealed class Recorder(string target, string stub, string database, Merchant merchant)
{
    private const string PaymentRows = """
        select to_jsonb(i) as intent, to_jsonb(a) as attempt
        from payment_intent i join payment_attempt a using (payment_id, merchant_id)
        where payment_id = @paymentId order by a.attempt_id
        """;
    private const string RefundRows = "select to_jsonb(r) from refund r where payment_id = @paymentId order by created_at";

    private readonly HttpClient _http = new() { BaseAddress = new Uri(target), Timeout = TimeSpan.FromSeconds(60) };
    /// <summary>Patient, because a refund that fails at the real Stripe takes minutes to do so.</summary>
    private readonly HttpClient _stub = new() { BaseAddress = new Uri(stub), Timeout = TimeSpan.FromMinutes(6) };

    public async Task RunAsync(string path)
    {
        var recording = new JsonObject();
        foreach (var scenario in Scenarios.All) recording[scenario.Name] = await RunAsync(scenario);
        await File.WriteAllTextAsync(path, recording.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Console.WriteLine($"recorded {Scenarios.All.Length} scenarios, {Scenarios.All.Sum(s => s.Steps.Length)} steps to {path}");
    }

    /// <summary>
    /// Runs the scenarios that change a status, with the stub as the merchant's server. Waits after each step, so that
    /// each message is recorded under the step that caused it.
    /// </summary>
    public async Task RunWebhooksAsync(string path, TimeSpan wait, string rust)
    {
        await SetAddressAsync(rust, $"{_stub.BaseAddress}_merchant/ok");
        try
        {
            var scenarios = Scenarios.All.Where(scenario => Scenarios.ThatTellTheMerchant.Contains(scenario.Name)).ToArray();
            var recording = new JsonObject();
            foreach (var scenario in scenarios) recording[scenario.Name] = await RunAsync(scenario, wait);
            await File.WriteAllTextAsync(path, recording.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Console.WriteLine($"recorded the webhooks of {scenarios.Length} scenarios to {path}");
        }
        finally
        {
            await SetAddressAsync(rust, null);
        }
    }

    /// <summary>
    /// Written to the database, because Rust's API refuses a local address. The empty update that follows makes every Rust process,
    /// the scheduler included, drop its cached copy of the profile.
    /// </summary>
    private async Task SetAddressAsync(string rust, string? address)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.ExecuteAsync("update business_profile set webhook_details = @details::json where profile_id = @ProfileId",
            new { details = address is null ? null : new JsonObject { ["webhook_url"] = address }.ToJsonString(), merchant.ProfileId });

        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("api-key", merchant.ApiKey);
        var response = await http.PostAsJsonAsync($"{rust}/account/{merchant.MerchantId}/business_profile/{merchant.ProfileId}", new JsonObject());
        response.EnsureSuccessStatusCode();
    }

    /// <summary>What the merchant was told since the last step, in order of the event's name, because two can arrive together.</summary>
    private async Task<JsonArray> ReadToldAsync(int known, TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        var told = new JsonArray();
        while (told.Count <= known && DateTime.UtcNow < until)
        {
            await Task.Delay(100);
            told = JsonNode.Parse(await _stub.GetStringAsync("/_told"))!.AsArray();
        }
        await using var connection = new NpgsqlConnection(database);
        var key = await connection.ExecuteScalarAsync<string>("select payment_response_hash_key from business_profile where profile_id = @ProfileId", new { merchant.ProfileId });
        return new JsonArray(told.Skip(known).Select(call =>
        {
            var body = call!["body"]!.ToString();
            return (JsonNode)new JsonObject
            {
                ["message"] = JsonNode.Parse(body),
                ["headers"] = call["headers"]!.DeepClone(),
                ["signed"] = call["signature"]!.ToString() == Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key!), Encoding.UTF8.GetBytes(body))),
            };
        }).OrderBy(call => call["message"]!["event_type"]!.ToString(), StringComparer.Ordinal).ToArray());
    }

    /// <param name="wait">Null to record the answers. Otherwise how long to wait for webhooks after each step, which are recorded instead.</param>
    private async Task<JsonObject> RunAsync(Scenario scenario, TimeSpan? wait = null)
    {
        var told = 0;
        await _stub.PostAsync("/_reset", null);
        var ids = new Dictionary<string, string>
        {
            ["merchant_id"] = merchant.MerchantId,
            ["connector_account_id"] = merchant.ConnectorAccountId,
            ["new_payment_id"] = $"pay_{Guid.NewGuid():N}"[..24],
            ["new_refund_id"] = $"ref_{Guid.NewGuid():N}"[..24],
        };
        var normaliser = new Normaliser(merchant);
        var steps = new JsonObject();

        foreach (var (step, index) in scenario.Steps.Select((step, index) => (step, index)))
        {
            foreach (var key in new[] { "payment_id", "refund_id" })
                if (step.Body?[key]?.ToString() == $"{{new_{key}}}") ids[key] = ids[$"new_{key}"];
            var (status, body) = await SendAsync(step, ids);
            foreach (var key in new[] { "payment_id", "refund_id", "connector_transaction_id" })
                if ((body as JsonObject)?[key]?.ToString() is { Length: > 0 } id) ids[key] = id;
            // Rust lists refunds in whatever order the database returns them.
            if ((body as JsonObject)?["refunds"] is JsonArray refunds)
                body["refunds"] = new JsonArray(refunds.OrderBy(refund => refund!["created_at"]!.ToString(), StringComparer.Ordinal).Select(refund => refund!.DeepClone()).ToArray());
            if (wait is { } patience)
            {
                var calls = step.Method == HttpMethod.Get ? [] : await ReadToldAsync(told, patience);
                told += calls.Count;
                steps[$"{index + 1}-{step.Name}"] = normaliser.Apply(calls);
                continue;
            }
            steps[$"{index + 1}-{step.Name}"] = new JsonObject { ["status"] = status, ["body"] = normaliser.Apply(body) };
        }

        if (wait is not null) return steps;
        return new JsonObject
        {
            ["steps"] = steps,
            ["database"] = ids.TryGetValue("payment_id", out var paymentId) ? normaliser.Apply(await ReadDatabaseAsync(paymentId)) : null,
            ["processor"] = normaliser.Apply(JsonNode.Parse(await _stub.GetStringAsync("/_log"))),
        };
    }

    private async Task<(int, JsonNode?)> SendAsync(Step step, Dictionary<string, string> ids)
    {
        string Fill(string text) => ids.Aggregate(text, (current, pair) => current.Replace($"{{{pair.Key}}}", pair.Value));

        using var request = new HttpRequestMessage(step.Method, Fill(step.Path));
        if (step.Authenticated) request.Headers.Add("api-key", merchant.ApiKey);
        if (step.Body is not null) request.Content = JsonContent.Create(JsonNode.Parse(Fill(step.Body.ToJsonString())));
        if (step.Event is { } happened) await SignAsync(request, happened with { Reference = Fill(happened.Reference) });

        using var response = await (step.AtProcessor ? _stub : _http).SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        return ((int)response.StatusCode, text.Length == 0 ? null : isJson ? JsonNode.Parse(text) : JsonValue.Create(text));
    }

    /// <summary>Builds and signs the event as Stripe does: HMAC-SHA256 over the time, a dot and the body.</summary>
    private async Task SignAsync(HttpRequestMessage request, WebhookEvent happened)
    {
        using var found = await _stub.GetAsync($"/_object/{happened.Reference}?type={happened.Type}");
        var subject = found.IsSuccessStatusCode
            ? JsonNode.Parse(await found.Content.ReadAsStringAsync())
            : new JsonObject { ["id"] = "pi_stub99999999", ["object"] = "payment_intent", ["amount"] = 1, ["currency"] = "usd", ["created"] = 1767225600, ["status"] = "succeeded", ["metadata"] = new JsonObject() };
        var body = new JsonObject
        {
            ["id"] = "evt_stub",
            ["object"] = "event",
            ["type"] = happened.Type,
            ["data"] = new JsonObject { ["object"] = subject },
        }.ToJsonString();

        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(happened.Secret), Encoding.UTF8.GetBytes($"{time}.{body}"));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Add("Stripe-Signature", $"t={time},v1={Convert.ToHexStringLower(signature)}");
    }

    private async Task<JsonNode> ReadDatabaseAsync(string paymentId)
    {
        await using var connection = new NpgsqlConnection(database);
        var payments = (await connection.QueryAsync<(string Intent, string Attempt)>(PaymentRows, new { paymentId })).ToList();
        var refunds = await connection.QueryAsync<string>(RefundRows, new { paymentId });
        return new JsonObject
        {
            ["intent"] = payments.Count > 0 ? JsonNode.Parse(payments[0].Intent) : null,
            ["attempts"] = new JsonArray(payments.Select(row => JsonNode.Parse(row.Attempt)).ToArray()),
            ["refunds"] = new JsonArray(refunds.Select(row => JsonNode.Parse(row)).ToArray()),
        };
    }
}
