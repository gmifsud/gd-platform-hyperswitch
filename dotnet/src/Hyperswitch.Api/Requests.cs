using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;

namespace Hyperswitch.Api;

/// <summary>
/// A request body. Fields that this router does not know end up in <see cref="Unported"/> and are refused,
/// because ignoring one could charge a customer on terms the merchant did not ask for.
/// </summary>
public abstract class RequestBody
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unported { get; set; }

    protected void RefuseUnported(string prefix = "")
    {
        foreach (var (name, value) in Unported ?? [])
            if (value.ValueKind != JsonValueKind.Null)
                throw ApiException.NotSupported($"The field {prefix}{name}");
    }

    protected static string? Raw(JsonElement? json) => json is { ValueKind: not JsonValueKind.Null } value ? value.GetRawText() : null;
}

public class ConfirmBody : RequestBody
{
    public string? PaymentMethod { get; set; }
    public string? PaymentMethodType { get; set; }
    public PaymentMethodBody? PaymentMethodData { get; set; }

    public ConfirmPayment? ToConfirmation(DateTimeOffset now)
    {
        RefuseUnported();
        if (PaymentMethod is not (null or "card")) throw ApiException.NotSupported($"The payment method {PaymentMethod}");
        if (PaymentMethodType is not (null or "credit" or "debit")) throw ApiException.NotSupported($"The payment method type {PaymentMethodType}");
        if (PaymentMethodData?.ToCard(now) is not { } card) return null;
        if (PaymentMethod is null) throw ApiException.MissingField("payment_method");
        return new ConfirmPayment(card, PaymentMethodType);
    }
}

public sealed partial class CreatePaymentBody : ConfirmBody
{
    public string? PaymentId { get; set; }
    public long? Amount { get; set; }
    public string? Currency { get; set; }
    public bool? Confirm { get; set; }
    public string? CaptureMethod { get; set; }
    public string? AuthenticationType { get; set; }
    public string? ProfileId { get; set; }
    public string? Description { get; set; }
    public string? ReturnUrl { get; set; }
    public JsonElement? Metadata { get; set; }

    public CreatePayment ToCommand(DateTimeOffset now)
    {
        if (Amount < 0) throw ApiException.InvalidJson($"invalid value `{Amount}`, expected a positive integer");
        if (Currency is not null && !Currencies.IsKnown(Currency))
            throw ApiException.InvalidJson($"unknown variant `{Currency}`, expected one of {string.Join(", ", Currencies.All.Select(code => $"`{code}`"))}");
        var confirmation = ToConfirmation(now);

        if (PaymentId is not null && !Identifier().IsMatch(PaymentId)) throw ApiException.InvalidFormat("payment_id", "up to 64 letters, digits, hyphens and underscores");
        if (Amount is not { } amount) throw ApiException.MissingField("amount");
        if (Currency is not { } currency) throw ApiException.MissingField("currency");
        if (amount == 0) throw ApiException.NotSupported("A payment of zero");
        if (AuthenticationType is not (null or "no_three_ds")) throw ApiException.NotSupported($"The authentication type {AuthenticationType}");
        if (Metadata is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) }) throw ApiException.InvalidFormat("metadata", "object");

        var captureMethod = CaptureMethod switch
        {
            null or "automatic" => Domain.CaptureMethod.Automatic,
            "manual" => Domain.CaptureMethod.Manual,
            _ => throw ApiException.NotSupported($"The capture method {CaptureMethod}"),
        };

        if (Confirm == true && confirmation is null) throw ApiException.MissingField("payment_method_data");
        if (Confirm != true && confirmation is not null) throw ApiException.NotSupported("Saving a card without confirming the payment");

        return new CreatePayment(PaymentId, amount, currency, captureMethod, ProfileId, Description, ReturnUrl, Raw(Metadata), confirmation);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    public static partial Regex Identifier();
}

public sealed class PaymentMethodBody : RequestBody
{
    public CardBody? Card { get; set; }

    public Card? ToCard(DateTimeOffset now)
    {
        RefuseUnported("payment_method_data.");
        return Card?.ToCard(now);
    }
}

public sealed class CardBody : RequestBody
{
    public string? CardNumber { get; set; }
    public string? CardExpMonth { get; set; }
    public string? CardExpYear { get; set; }
    public string? CardCvc { get; set; }
    public string? CardHolderName { get; set; }

    /// <summary>Rules and messages: crates/router/src/core/payments/helpers.rs, validate_card_expiry and validate_card_cvc.</summary>
    public Card ToCard(DateTimeOffset now)
    {
        RefuseUnported("payment_method_data.card.");
        var number = Required(CardNumber, "card_number").Replace(" ", "");
        if (!CardNumbers.IsValid(number)) throw ApiException.InvalidJson("card number invalid");

        var month = Required(CardExpMonth, "card_exp_month");
        var year = Required(CardExpYear, "card_exp_year");
        if (!byte.TryParse(month, out var monthNumber)) throw ApiException.InvalidValue("card_exp_month");
        if (monthNumber is < 1 or > 12) throw ApiException.PreconditionFailed("Invalid Expiry Month");
        if (!ushort.TryParse(year.Length == 2 ? $"20{year}" : year, out var yearNumber)) throw ApiException.InvalidValue("card_exp_year");
        if (yearNumber < now.Year || yearNumber > 9999) throw ApiException.PreconditionFailed("Invalid Expiry Year");
        if (yearNumber == now.Year && monthNumber < now.Month) throw ApiException.PreconditionFailed("Card Expired");

        var cvc = Required(CardCvc, "card_cvc");
        if (cvc.Length is < 3 or > 4) throw ApiException.PreconditionFailed("Invalid card_cvc length");
        if (!cvc.All(char.IsAsciiDigit)) throw ApiException.InvalidValue("card_cvc");

        return new Card(number, month, year, cvc, CardHolderName);
    }

    private static string Required(string? value, string field) => value ?? throw ApiException.InvalidJson($"missing field `{field}`");
}

public sealed class CaptureBody : RequestBody
{
    public long? AmountToCapture { get; set; }

    public long? ToAmount()
    {
        RefuseUnported();
        return AmountToCapture;
    }
}

public sealed class CancelBody : RequestBody
{
    public string? CancellationReason { get; set; }

    public string? ToReason()
    {
        RefuseUnported();
        return CancellationReason;
    }
}

public sealed class RefundBody : RequestBody
{
    public string? RefundId { get; set; }
    public string? PaymentId { get; set; }
    public long? Amount { get; set; }
    public string? Reason { get; set; }
    public string? RefundType { get; set; }
    public JsonElement? Metadata { get; set; }

    public CreateRefund ToCommand()
    {
        RefuseUnported();
        if (PaymentId is null) throw ApiException.InvalidJson("missing field `payment_id`");
        if (RefundType is not (null or "instant")) throw ApiException.NotSupported($"The refund type {RefundType}");
        if (RefundId is not null && !CreatePaymentBody.Identifier().IsMatch(RefundId)) throw ApiException.InvalidFormat("refund_id", "up to 64 letters, digits, hyphens and underscores");
        return new CreateRefund(RefundId, PaymentId, Amount, Reason, Raw(Metadata));
    }
}

public static class CardNumbers
{
    /// <summary>Length and Luhn checksum.</summary>
    public static bool IsValid(string number)
    {
        if (number.Length is < 8 or > 19 || !number.All(char.IsAsciiDigit)) return false;
        var sum = 0;
        for (var position = 0; position < number.Length; position++)
        {
            var digit = number[^(position + 1)] - '0';
            if (position % 2 == 1) digit = digit > 4 ? digit * 2 - 9 : digit * 2;
            sum += digit;
        }
        return sum % 10 == 0;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CreatePaymentBody))]
[JsonSerializable(typeof(ConfirmBody))]
[JsonSerializable(typeof(CaptureBody))]
[JsonSerializable(typeof(CancelBody))]
[JsonSerializable(typeof(RefundBody))]
public sealed partial class RequestJson : JsonSerializerContext;
