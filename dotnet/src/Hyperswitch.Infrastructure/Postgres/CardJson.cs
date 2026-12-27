using System.Text.Json;
using System.Text.Json.Nodes;
using Hyperswitch.Application;

namespace Hyperswitch.Infrastructure.Postgres;

/// <summary>The router's JSON for a stored card. Source: <c>AdditionalCardInfo</c>, crates/api_models/src/payments.rs.</summary>
internal static class CardJson
{
    /// <summary>Card facts that the router looks up in a table of issuers. That table is not ported.</summary>
    private static readonly string[] Unported =
    [
        "auth_code", "bank_code", "card_type", "card_issuer", "card_network",
        "card_subtype", "is_regulated", "funding_source", "card_extended_bin",
        "card_segment_type", "signature_network", "authentication_data", "card_issuing_country", "card_issuing_country_code",
    ];

    public static string? Write(CardSummary? card)
    {
        if (card is null) return null;
        var fields = new JsonObject
        {
            ["last4"] = card.Last4,
            ["card_isin"] = card.Bin,
            ["card_exp_month"] = card.ExpiryMonth,
            ["card_exp_year"] = card.ExpiryYear,
            ["card_holder_name"] = card.HolderName,
        };
        fields["payment_checks"] = card.Checks is null ? null : JsonNode.Parse(card.Checks);
        foreach (var name in Unported) fields[name] = null;
        return new JsonObject { ["card"] = fields }.ToJsonString();
    }

    public static CardSummary? Read(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        var card = document.RootElement.GetProperty("card");
        return new CardSummary(
            card.GetProperty("last4").GetString()!, card.GetProperty("card_isin").GetString()!,
            card.GetProperty("card_exp_month").GetString()!, card.GetProperty("card_exp_year").GetString()!,
            card.GetProperty("card_holder_name").GetString(),
            card.TryGetProperty("payment_checks", out var checks) && checks.ValueKind == JsonValueKind.Object ? checks.GetRawText() : null);
    }
}
