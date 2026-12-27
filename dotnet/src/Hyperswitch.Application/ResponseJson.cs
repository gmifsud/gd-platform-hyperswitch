using System.Globalization;
using System.Text;
using System.Text.Json;
using Hyperswitch.Domain;

namespace Hyperswitch.Application;

/// <summary>
/// Writes responses, and what merchants are told by webhook, in the Rust router's shape. That router sends every field it knows, null when unset, so the fields
/// of features that are not ported are sent as null. Clients that check for a key keep working.
/// </summary>
public static class ResponseJson
{
    private static readonly string[] UnportedPaymentFields =
    [
        "shipping_cost", "initiator", "customer_id", "customer", "disputes",
        "mandate_id", "mandate_data", "setup_future_usage", "off_session", "capture_on",
        "payment_token", "shipping", "billing", "order_details", "email",
        "name", "phone", "statement_descriptor_name", "statement_descriptor_suffix", "next_action",
        "payment_experience", "connector_label", "business_country", "business_label", "business_sub_label",
        "allowed_payment_method_types", "manual_retry_allowed", "frm_message", "connector_metadata", "connector_response_metadata",
        "payment_link", "surcharge_details", "applied_offer", "merchant_decision", "authorization_count",
        "incremental_authorizations", "external_authentication_details", "fingerprint", "fingerprint_type", "browser_info",
        "payment_channel", "payment_method_id", "payment_account_reference", "network_transaction_link_id",
        "payment_method_status", "split_payments", "frm_metadata", "extended_authorization_last_applied_at",
        "request_extended_authorization", "capture_before", "merchant_order_reference_id", "order_tax_amount", "connector_mandate_id",
        "is_iframe_redirection_enabled", "whole_connector_response", "enable_partial_authorization", "enable_overcapture",
        "is_stored_credential", "mit_category", "billing_descriptor", "is_account_funded_transaction", "recipient_details",
        "tokenization", "partner_merchant_identifier_details", "payment_method_tokenization_details", "installment_options", "installment_data",
        "sender_payment_instrument_id", "enable_avs_check",
    ];

    private static readonly string[] UnportedCardFields =
    [
        "card_type", "card_subtype", "card_segment_type", "funding_source", "card_network",
        "card_issuer", "card_issuing_country", "card_extended_bin", "authentication_data",
        "auth_code",
    ];

    private static readonly string[] UnportedFeatureFields =
    [
        "redirect_response", "search_tags", "apple_pay_recurring_details", "pix_additional_details", "boleto_additional_details",
        "pix_automatico_additional_details", "finix_additional_details", "multi_currency_processing",
    ];

    private static readonly string[] UnportedRefundFields = ["split_refunds", "raw_connector_response", "feature_metadata"];

    public static void Write(Utf8JsonWriter json, Payment payment, string? publishableKey)
    {
        json.WriteStartObject();
        json.WriteString("payment_id", payment.PaymentId);
        json.WriteString("merchant_id", payment.MerchantId);
        json.WriteString("processor_merchant_id", payment.MerchantId);
        json.WriteString("profile_id", payment.ProfileId);
        json.WriteString("status", payment.Status.ToSnakeCase());
        json.WriteNumber("amount", payment.Amount);
        json.WriteNumber("net_amount", payment.Amount);
        json.WriteNumber("amount_capturable", payment.AmountCapturable);
        WriteNumber(json, "amount_received", payment.AmountCaptured);
        json.WriteString("currency", payment.Currency);
        json.WriteString("client_secret", payment.ClientSecret);
        json.WriteString("sdk_authorization", SdkAuthorization(payment, publishableKey));
        WriteTime(json, "created", payment.CreatedAt);
        WriteTime(json, "modified_at", payment.ModifiedAt);
        WriteTime(json, "updated", payment.ModifiedAt);
        WriteTime(json, "expires_on", payment.ExpiresAt);
        json.WriteString("description", payment.Description);
        json.WriteString("return_url", payment.ReturnUrl);
        WriteRaw(json, "metadata", payment.Metadata);
        json.WriteNumber("attempt_count", 1);

        json.WriteString("capture_method", payment.CaptureMethod.ToSnakeCase());
        json.WriteString("capture_method_applied", payment.IsConfirmed ? payment.CaptureMethod.ToSnakeCase() : null);
        json.WriteString("authentication_type", "no_three_ds");
        json.WriteBoolean("external_3ds_authentication_attempted", false);
        json.WriteBoolean("force_3ds_challenge", false);
        json.WriteBoolean("force_3ds_challenge_trigger", false);

        json.WriteString("payment_method", payment.IsConfirmed ? "card" : null);
        json.WriteString("payment_method_type", payment.PaymentMethodType);
        json.WriteString("card_discovery", payment.IsConfirmed ? "manual" : null);
        WriteCard(json, payment.Card);

        json.WriteString("connector", payment.Connector);
        json.WriteString("merchant_connector_id", payment.ConnectorAccountId);
        json.WriteString("connector_transaction_id", payment.ConnectorTransactionId);
        json.WriteString("connector_customer_id", payment.ConnectorCustomerId);
        json.WriteString("reference_id", payment.Failure is null ? payment.ConnectorTransactionId : null);
        json.WriteString("cancellation_reason", payment.CancellationReason);
        json.WriteString("network_transaction_id", payment.NetworkTransactionId);
        WriteFlag(json, "extended_authorization_applied", payment.ExtendedAuthorizationApplied);
        WriteFlag(json, "is_overcapture_enabled", payment.OvercaptureEnabled);

        json.WritePropertyName("incremental_authorization_allowed");
        if (payment.IsConfirmed) json.WriteBooleanValue(false);
        else json.WriteNullValue();
        WriteFeatures(json, payment.IsConfirmed);
        WriteFailure(json, payment.Failure);
        WriteRaw(json, "error_details", FailureJson.ErrorDetails(payment.Failure));
        WriteRaw(json, "network_details", FailureJson.NetworkDetails(payment.Failure));
        WriteRefunds(json, payment.Refunds);

        WriteNulls(json, UnportedPaymentFields);
        json.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter json, Refund refund)
    {
        json.WriteStartObject();
        json.WriteString("refund_id", refund.RefundId);
        json.WriteString("payment_id", refund.PaymentId);
        json.WriteNumber("amount", refund.Amount);
        json.WriteString("currency", refund.Currency);
        json.WriteString("status", refund.Status switch
        {
            RefundStatus.Success => "succeeded",
            RefundStatus.Failure or RefundStatus.TransactionFailure => "failed",
            RefundStatus.ManualReview => "review",
            _ => "pending",
        });
        json.WriteString("reason", refund.Reason);
        WriteRaw(json, "metadata", refund.Metadata);
        WriteFailure(json, refund.Failure);
        WriteTime(json, "created_at", refund.CreatedAt);
        WriteTime(json, "updated_at", refund.ModifiedAt);
        json.WriteString("connector", refund.Connector);
        json.WriteString("profile_id", refund.ProfileId);
        json.WriteString("merchant_connector_id", refund.ConnectorAccountId);
        json.WriteString("connector_refund_id", refund.ConnectorRefundId);
        WriteNulls(json, UnportedRefundFields);
        json.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter json, ApiException error)
    {
        json.WriteStartObject();
        json.WriteStartObject("error");
        json.WriteString(error.TypeField, error.Type);
        json.WriteString("message", error.Message);
        json.WriteString("code", error.Code);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteCard(Utf8JsonWriter json, CardSummary? card)
    {
        if (card is null)
        {
            json.WriteNull("payment_method_data");
            return;
        }
        json.WriteStartObject("payment_method_data");
        json.WriteStartObject("card");
        json.WriteString("last4", card.Last4);
        json.WriteString("card_isin", card.Bin);
        json.WriteString("card_exp_month", card.ExpiryMonth);
        json.WriteString("card_exp_year", card.ExpiryYear);
        json.WriteString("card_holder_name", card.HolderName);
        WriteRaw(json, "payment_checks", card.Checks);
        WriteNulls(json, UnportedCardFields);
        json.WriteEndObject();
        json.WriteNull("billing");
        json.WriteEndObject();
    }

    private static void WriteFeatures(Utf8JsonWriter json, bool confirmed)
    {
        if (!confirmed)
        {
            json.WriteNull("feature_metadata");
            return;
        }
        json.WriteStartObject("feature_metadata");
        WriteNulls(json, UnportedFeatureFields);
        json.WriteEndObject();
    }

    private static void WriteFailure(Utf8JsonWriter json, ConnectorFailure? failure)
    {
        json.WriteString("error_code", failure?.Code);
        json.WriteString("error_message", failure?.Reason ?? failure?.Message);
        json.WriteString("unified_code", failure is null ? null : ConnectorFailure.UnifiedCode);
        json.WriteString("unified_message", failure is null ? null : ConnectorFailure.UnifiedMessage);
        json.WriteString("issuer_error_code", failure?.IssuerCode);
        json.WriteString("issuer_error_message", failure?.IssuerMessage);
    }

    private static void WriteRefunds(Utf8JsonWriter json, IReadOnlyList<Refund> refunds)
    {
        if (refunds.Count == 0)
        {
            WriteNulls(json, ["refunds", "state_metadata"]);
            return;
        }
        json.WriteStartArray("refunds");
        foreach (var refund in refunds) Write(json, refund);
        json.WriteEndArray();

        var refunded = refunds.Where(refund => refund.Status == RefundStatus.Success).Sum(refund => refund.Amount);
        if (refunded == 0)
        {
            json.WriteNull("state_metadata");
            return;
        }
        json.WriteStartObject("state_metadata");
        json.WriteNumber("total_refunded_amount", refunded);
        WriteNulls(json, ["post_capture_void", "total_disputed_amount"]);
        json.WriteEndObject();
    }

    /// <summary>
    /// What a browser SDK needs to address the payment. Rust adds a client session id on create. It is left out here,
    /// because this router does not accept client-side calls yet.
    /// </summary>
    private static string SdkAuthorization(Payment payment, string? publishableKey) => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $"profile_id={payment.ProfileId},publishable_key={publishableKey},client_secret={payment.ClientSecret},payment_id={payment.PaymentId}"));

    public static void WriteTime(Utf8JsonWriter json, string name, DateTime value) =>
        json.WriteString(name, value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

    private static void WriteNumber(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } number) json.WriteNumber(name, number);
        else json.WriteNull(name);
    }

    private static void WriteFlag(Utf8JsonWriter json, string name, bool? value)
    {
        if (value is { } flag) json.WriteBoolean(name, flag);
        else json.WriteNull(name);
    }

    private static void WriteRaw(Utf8JsonWriter json, string name, string? value)
    {
        json.WritePropertyName(name);
        if (value is null) json.WriteNullValue();
        else json.WriteRawValue(value);
    }

    private static void WriteNulls(Utf8JsonWriter json, ReadOnlySpan<string> names)
    {
        foreach (var name in names) json.WriteNull(name);
    }
}
