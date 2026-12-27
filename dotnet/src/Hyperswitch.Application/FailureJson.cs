using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Hyperswitch.Application;

/// <summary>The router's JSON for a processor failure. It is the same in the database and in responses.</summary>
public static class FailureJson
{
    public static string? NetworkDetails(ConnectorFailure? failure) => failure is null ? null : Build(json =>
    {
        json.WriteStartObject();
        json.WriteString("network_advice_code", failure.NetworkAdviceCode);
        json.WriteEndObject();
    });

    public static string? ErrorDetails(ConnectorFailure? failure) => failure is null ? null : Build(json =>
    {
        json.WriteStartObject();

        json.WriteStartObject("unified_details");
        json.WriteString("category", ConnectorFailure.UnifiedCode);
        json.WriteString("message", ConnectorFailure.UnifiedMessage);
        json.WriteNull("standardised_code");
        json.WriteNull("description");
        json.WriteNull("user_guidance_message");
        json.WriteNull("recommended_action");
        json.WriteEndObject();

        json.WriteStartObject("issuer_details");
        json.WriteString("code", failure.IssuerCode);
        json.WriteString("message", failure.IssuerMessage);
        if (failure.NetworkAdviceCode is { } advice)
        {
            json.WriteStartObject("network_details");
            json.WriteNull("name");
            json.WriteString("advice_code", advice);
            json.WriteNull("advice_message");
            json.WriteEndObject();
        }
        else
        {
            json.WriteNull("network_details");
        }
        json.WriteEndObject();

        json.WriteStartObject("connector_details");
        json.WriteString("code", failure.Code);
        json.WriteString("message", failure.Message);
        json.WriteString("reason", failure.Reason);
        json.WriteEndObject();

        json.WriteEndObject();
    });

    private static string Build(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer)) write(json);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
