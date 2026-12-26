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
    ];

    public static bool Accepts(string path, string dotnet) => Entries.Any(entry => entry.Path.IsMatch(path) && entry.Dotnet.IsMatch(dotnet));

    private static (Regex, Regex, string) Entry(string path, string dotnet, string reason) => (new Regex(path), new Regex(dotnet), reason);
}
