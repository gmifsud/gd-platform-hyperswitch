using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hyperswitch.Parity;

public sealed record Merchant(string MerchantId, string ApiKey, string ProfileId, string ConnectorAccountId)
{
    public const string WebhookSecret = "whsec_parity";

    public static async Task<Merchant> LoadAsync(string path) =>
        JsonSerializer.Deserialize<Merchant>(await File.ReadAllTextAsync(path))!;

    /// <summary>Onboards through the Rust admin API, so .NET is tested against keys and secrets that Rust wrote.</summary>
    public static async Task CreateAsync(string admin, string adminKey, string path)
    {
        using var http = new HttpClient { BaseAddress = new Uri(admin) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"admin-api-key={adminKey}");

        var merchantId = $"parity_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var account = await PostAsync(http, "/accounts", new JsonObject { ["merchant_id"] = merchantId, ["merchant_name"] = "Parity" });
        var profileId = account["default_profile"]!.ToString();
        var key = await PostAsync(http, $"/api_keys/{merchantId}", new JsonObject { ["name"] = "parity", ["expiration"] = "never" });

        // Connectors are created with the merchant's own key rather than the admin key.
        http.DefaultRequestHeaders.Remove("Authorization");
        http.DefaultRequestHeaders.Add("api-key", key["api_key"]!.ToString());
        var connector = await PostAsync(http, $"/account/{merchantId}/connectors", new JsonObject
        {
            ["connector_type"] = "payment_processor",
            ["connector_name"] = "stripe",
            ["profile_id"] = profileId,
            ["connector_account_details"] = new JsonObject { ["auth_type"] = "HeaderKey", ["api_key"] = "stub_processor_key" },
            ["test_mode"] = true,
            ["connector_webhook_details"] = new JsonObject { ["merchant_secret"] = WebhookSecret },
            ["payment_methods_enabled"] = new JsonArray(new JsonObject
            {
                ["payment_method"] = "card",
                ["payment_method_types"] = new JsonArray(CardType("credit"), CardType("debit")),
            }),
        });

        var merchant = new Merchant(merchantId, key["api_key"]!.ToString(), profileId, connector["merchant_connector_id"]!.ToString());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(merchant));
        Console.WriteLine($"created {merchantId}");
    }

    private static JsonObject CardType(string type) => new()
    {
        ["payment_method_type"] = type,
        ["card_networks"] = new JsonArray("Visa", "Mastercard"),
        ["minimum_amount"] = 1,
        ["maximum_amount"] = 68607706,
        ["recurring_enabled"] = true,
        ["installment_payment_enabled"] = false,
    };

    private static async Task<JsonNode> PostAsync(HttpClient http, string path, JsonObject body)
    {
        var response = await http.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        return response.IsSuccessStatusCode
            ? JsonNode.Parse(text)!
            : throw new InvalidOperationException($"POST {path} returned {(int)response.StatusCode}: {text}");
    }
}
