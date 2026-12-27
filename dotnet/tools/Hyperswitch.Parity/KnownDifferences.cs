using System.Text.RegularExpressions;

namespace Hyperswitch.Parity;

/// <summary>
/// Differences that were examined and accepted. Each needs a reason, and names the value .NET must give,
/// so a change in the accepted value fails the diff as well.
/// </summary>
public static class KnownDifferences
{
    private const string BrowserDetails = "Rust stores the caller's address and language for fraud and 3-D Secure checks, which are not ported.";
    private const string RefundTotalLag = "Rust adds up refunds after it has answered, so its next read can miss the latest one. .NET saves the total with the refund.";
    private const string CapturedThenCancelled = "Rust marks a partly captured payment as cancelled without telling the processor, although the money was taken. .NET refuses.";
    private const string UnknownOutcome = "Rust answers 500 when the processor's answer is lost, although the money may have moved. .NET answers that the payment or refund is still in progress.";
    private const string Recovered = "Rust cannot use the webhook of an authorisation whose answer was lost, because it saved no transaction id. .NET takes the id from the webhook, and the payment continues.";
    private const string AskedAgain = "Rust takes the status from the webhook. .NET asks the processor, so that a repeated or late webhook cannot set an old status.";
    private const string RefundId = "Rust does not save the processor's id of a refund that it learns from a webhook.";
    private const string RefundFailure = "Rust saves no error when a refund fails later. The connector service reports the processor's, or a placeholder.";
    private const string Unverified = "Rust answers a webhook with a wrong signature by asking the processor, up to a rate limit. .NET refuses it.";

    private static readonly (Regex Path, Regex Dotnet, string Reason)[] Entries =
    [
        Entry("/sdk_authorization$", "^\"profile_id=.*\\\\u003E,payment_id=.*\"$", "The client session id is left out, because client-side calls are not ported."),
        Entry("/intent/feature_metadata/gateway_system$", "^\"unified_connector_service\"$", "Records the route to the processor. .NET always uses the connector service; Rust called Stripe itself."),
        Entry("/connector_mandate_detail$", "^null$", "Recurring payments are not ported."),
        Entry("/straight_through_algorithm$", "^null$", "Routing rules are not ported."),
        Entry("/browser_info$", "^null$", BrowserDetails),
        Entry(@"/form/payment_method_data\[ip\]$", "absent", BrowserDetails),
        Entry("^/(full-refund|refund-after-partial-capture)/steps/.*-get/body/state_metadata$", "\"total_refunded_amount\":(6500|2500),", RefundTotalLag),
        Entry("^/cancel-after-partial-capture/steps/3-cancel$", "^400 .*cannot cancel this payment", CapturedThenCancelled),
        Entry("^/cancel-after-partial-capture/.*/status$", "^\"(partially_captured|partial_charged)\"$", CapturedThenCancelled),

        Entry("^/webhook-after-lost-authorisation/3-payment_intent.succeeded/0/message/event_type$", "^\"payment_succeeded\"$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/steps/1-create$", "^200 .*\"status\":\"processing\"", UnknownOutcome),
        Entry("^/webhook-after-lost-refund/steps/2-refund-777$", "^200 .*\"status\":\"pending\"", UnknownOutcome),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/incremental_authorization_allowed$", "^false$", UnknownOutcome),
        Entry("^/webhook-after-lost-(manual-)?authorisation/steps/\\d-payment_intent[a-z_.]*$", "^200 null$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/status$", "^\"(succeeded|requires_capture|charged)\"$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/(amount_received|amount_captured|amount_capturable)$", "^6500$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/(connector_transaction_id|reference_id|connector_response_reference_id)$", "^\"\\\\u003Cpi-1\\\\u003E\"$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/payment_checks$", "\"cvc_check\":\"pass\"", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/network_transaction_id$", "^\"\\d+\"$", Recovered),
        Entry("^/webhook-after-lost-(manual-)?authorisation/.*/(extended_authorization_applied|is_overcapture_enabled)$", "^false$", Recovered),
        Entry("^/webhook-after-lost-manual-authorisation/steps/4-capture-all$", "^200 .*\"status\":\"succeeded\"", Recovered),
        Entry("^/webhook-after-lost-manual-authorisation/processor/3$", "/capture\"", Recovered),
        Entry("^/webhook-(after-lost|captured|cancelled|refund)-.*/processor/[23]$", "^{\"method\":\"GET\"", AskedAgain),
        Entry("^/webhook-after-lost-refund/.*/connector_refund_id$", "^\"\\\\u003Cre-1\\\\u003E\"$", RefundId),
        Entry("^/webhook-after-lost-refund/.*/refund_arn$", "^\"\"$", RefundId),
        Entry("^/webhook-refund-fails-later/.*/(refund_)?error_(code|message)$", "^\"(No error (code|message)|expired_or_canceled_card)\"$", RefundFailure),
        Entry("^/webhook-refund-fails-later/.*/unified_(code|message)$", "^\"(UE_9000|Something went wrong)\"$", RefundFailure),
        Entry("^/webhook-refund-fails-later/steps/6-get/body/state_metadata$", "^null$", "Rust shows a refunded total of zero. .NET shows none."),
        Entry("^/webhook-wrong-signature/steps/3-payment_intent.succeeded$", "^401 .*WE_01", Unverified),
        Entry("^/webhook-wrong-signature/.*/status$", "^\"(requires_capture|authorized)\"$", Unverified),
        Entry("^/webhook-wrong-signature/.*/(amount_received|amount_captured|connector_mandate_id)$", "^null$", Unverified),
        Entry("^/webhook-wrong-signature/.*/amount_capturable$", "^6500$", Unverified),
        Entry("^/webhook-wrong-signature/processor/3$", "absent", Unverified),
        Entry("^/webhook-unknown-resources/steps/3-unknown-connector/body/error/reason$", "absent", "The reason repeats the id from the address."),
    ];

    public static bool Accepts(string path, string dotnet) => Entries.Any(entry => entry.Path.IsMatch(path) && entry.Dotnet.IsMatch(dotnet));

    private static (Regex, Regex, string) Entry(string path, string dotnet, string reason) => (new Regex(path), new Regex(dotnet), reason);
}
