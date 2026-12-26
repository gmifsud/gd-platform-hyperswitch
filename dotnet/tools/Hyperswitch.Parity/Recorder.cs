using System.Net.Http.Json;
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
    private readonly HttpClient _stub = new() { BaseAddress = new Uri(stub) };

    public async Task RunAsync(string path)
    {
        var recording = new JsonObject();
        foreach (var scenario in Scenarios.All) recording[scenario.Name] = await RunAsync(scenario);
        await File.WriteAllTextAsync(path, recording.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Console.WriteLine($"recorded {Scenarios.All.Length} scenarios, {Scenarios.All.Sum(s => s.Steps.Length)} steps to {path}");
    }

    private async Task<JsonObject> RunAsync(Scenario scenario)
    {
        await _stub.PostAsync("/_reset", null);
        var ids = new Dictionary<string, string>();
        var normaliser = new Normaliser(merchant);
        var steps = new JsonObject();

        foreach (var (step, index) in scenario.Steps.Select((step, index) => (step, index)))
        {
            var (status, body) = await SendAsync(step, ids);
            foreach (var key in new[] { "payment_id", "refund_id" })
                if (body?[key]?.ToString() is { Length: > 0 } id) ids[key] = id;
            steps[$"{index + 1}-{step.Name}"] = new JsonObject { ["status"] = status, ["body"] = normaliser.Apply(body) };
        }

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

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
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
