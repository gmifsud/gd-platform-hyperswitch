using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hyperswitch.Parity;

/// <summary>
/// Replaces values that legitimately differ between runs with stable placeholders.
/// Identifiers are numbered in order of first appearance, so a wrong reference still shows up as a difference.
/// </summary>
public sealed partial class Normaliser(Merchant merchant)
{
    private readonly Dictionary<string, string> _names = new()
    {
        [merchant.MerchantId] = "<merchant>",
        [merchant.ProfileId] = "<profile>",
        [merchant.ConnectorAccountId] = "<connector-account>",
    };

    public JsonNode? Apply(JsonNode? node) => node switch
    {
        JsonObject source => new JsonObject(source.Select(pair => KeyValuePair.Create(pair.Key, Apply(pair.Key, pair.Value)))),
        JsonArray source => new JsonArray(source.Select(Apply).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => Text(text),
        _ => node?.DeepClone(),
    };

    private JsonNode? Apply(string field, JsonNode? value) => (field, value) switch
    {
        // Base64 of a list of identifiers, so its content is compared rather than its encoding.
        ("sdk_authorization", JsonValue encoded) => Text(Encoding.UTF8.GetString(Convert.FromBase64String(encoded.ToString()))),
        // Random, and written nowhere else that could be checked against it.
        ("connector_mandate_request_reference_id", JsonValue) => "<random>",
        ("event_id", JsonValue) => "<random>",
        // Times in the processor's own format.
        ("created" or "canceled_at", JsonValue time) when time.TryGetValue<long>(out _) => "<timestamp>",
        // Names such as refund_succeeded look like identifiers.
        ("event_type", JsonValue) => value.DeepClone(),
        _ => Apply(value),
    };

    private string Text(string text)
    {
        if (Timestamp().IsMatch(text)) return "<timestamp>";
        text = JsonPosition().Replace(text, "");
        if (EncryptedBytes().IsMatch(text)) return "<encrypted>";
        foreach (var (value, name) in _names.Where(pair => pair.Value.Length > 0 && pair.Value[0] == '<').Take(3)) text = text.Replace(value, name);
        return Identifier().Replace(text, match =>
        {
            if (!_names.TryGetValue(match.Value, out var name))
            {
                var kind = match.Groups["kind"].Value;
                var ordinal = _names.Values.Count(existing => existing.StartsWith($"<{kind}-", StringComparison.Ordinal)) + 1;
                _names[match.Value] = name = $"<{kind}-{ordinal}>";
            }
            return name;
        });
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z?$")]
    private static partial Regex Timestamp();

    /// <summary>Where Rust's JSON parser stopped. Another parser counts differently.</summary>
    [GeneratedRegex(@" at line \d+ column \d+$")]
    private static partial Regex JsonPosition();

    [GeneratedRegex(@"^\\x[0-9a-f]{40,}$")]
    private static partial Regex EncryptedBytes();

    [GeneratedRegex(@"(?<kind>secret)_[A-Za-z0-9]{20,}|(?<kind>pay|ref|refid|refund|pi|ch|re|pm|req|org|cus|pk_dev|client_sess)_(stub)?[A-Za-z0-9]{8,}")]
    private static partial Regex Identifier();
}
