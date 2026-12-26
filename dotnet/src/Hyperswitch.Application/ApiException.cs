namespace Hyperswitch.Application;

/// <summary>
/// An error the caller sees. Types, codes and messages are the Rust router's.
/// Source: crates/hyperswitch_domain_models/src/errors/api_error_response.rs.
/// </summary>
/// <param name="typeField">The router names the type field differently when the body cannot be parsed.</param>
public sealed class ApiException(int status, string type, string code, string message, string typeField = "type") : Exception(message)
{
    private const string InvalidRequest = "invalid_request";

    public int Status => status;
    public string Type => type;
    public string TypeField => typeField;
    public string Code => code;

    public static ApiException Unauthorized() => new(401, InvalidRequest, "IR_01", "API key not provided or invalid API key used");
    public static ApiException MissingField(string field) => new(400, InvalidRequest, "IR_04", $"Missing required param: {field}");
    public static ApiException InvalidFormat(string field, string expected) => new(422, InvalidRequest, "IR_05", $"{field} contains invalid data. Expected format is {expected}");
    public static ApiException InvalidRequestData(string message) => new(422, InvalidRequest, "IR_06", message);
    public static ApiException InvalidValue(string field) => new(400, InvalidRequest, "IR_07", $"Invalid value provided: {field}");
    public static ApiException InvalidJson(string reason) => new(400, InvalidRequest, "IR_06", $"Json deserialize error: {reason}", "error_type");
    public static ApiException NoEligibleConnector() => new(400, InvalidRequest, "IR_39", "No eligible connector was found for the current payment method configuration");
    public static ApiException TooManyRefunds() => new(400, InvalidRequest, "IR_12", "Reached maximum refund attempts");
    public static ApiException RefundExceedsPayment() => new(400, InvalidRequest, "IR_13", "The refund amount exceeds the amount captured");
    public static ApiException UnexpectedState(string flow, string field, string value, string expected) =>
        new(400, InvalidRequest, "IR_14", $"This Payment could not be {flow} because it has a {field} of {value}. The expected state is {expected}");
    public static ApiException PreconditionFailed(string message) => new(400, InvalidRequest, "IR_16", message);
    public static ApiException PaymentNotFound() => new(404, InvalidRequest, "HE_02", "Payment does not exist in our records");
    public static ApiException RefundNotFound() => new(404, InvalidRequest, "HE_02", "Refund does not exist in our records.");
    public static ApiException DuplicatePayment() => new(400, "duplicate_request", "HE_01", "The payment with the specified payment_id already exists in our records");
    public static ApiException DuplicateRefund() => new(400, "duplicate_request", "HE_01", "Duplicate refund request. Refund already attempted with the refund ID");

    /// <summary>Rust answers 422 with an unrelated webhook message here; a conflict status is deliberate.</summary>
    public static ApiException ResourceBusy() => new(409, "lock_timeout", "HE_00", "Resource is busy. Please try again later.");

    public static ApiException ProcessorUnreachable() => new(503, "api", "HE_00", "The payment processor cannot be reached. The payment was not attempted and can be confirmed again");
    public static ApiException ConnectorAccountNotFound() => new(404, InvalidRequest, "HE_02", "Merchant connector account does not exist in our records");
    public static ApiException WebhookUnverified() => new(401, InvalidRequest, "WE_01", "Webhook authentication failed");
    public static ApiException WebhookUnreadable() => new(400, InvalidRequest, "WE_02", "Bad request body received");
    public static ApiException WebhookResourceNotFound() => new(404, InvalidRequest, "WE_04", "Webhook resource was not found");
    public static ApiException WebhookNotRead() => new(503, "api", "HE_00", "The event could not be read. Please send it again");
    public static ApiException RustUnreachable() => new(503, "api", "HE_00", "The Rust router cannot be reached. The request was not processed");
    public static ApiException RustOutcomeUnknown() => new(502, "api", "HE_00", "The Rust router did not answer. The request may have been processed");
    public static ApiException Internal() => new(500, "api", "HE_00", "Something went wrong");

    /// <summary>For anything outside the ported slice. Refusing is safer than ignoring what was asked for.</summary>
    public static ApiException NotSupported(string what) => new(501, "not_supported", "IR_00", $"{what} is not supported by the .NET router yet");
}
