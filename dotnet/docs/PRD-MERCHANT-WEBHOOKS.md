---
title: "PRD: webhooks to merchants"
type: prd
status: draft-for-review
created: 2026-12-26
baseline: juspay/hyperswitch 2026.11.03.0 (7e68e52)
tags: [hyperswitch, dotnet, prd, webhooks]
---

# PRD: webhooks to merchants

## Problem

Rust tells merchants about every payment and refund that changes, by calling an address they configured. .NET does not. A merchant that relies on
these calls cannot be rolled out.

## Scope

| In | Out |
|---|---|
| The same events as Rust for payments and refunds that .NET owns | Disputes, which Rust already sends |
| The merchant's settings: address, chosen statuses, signature, extra headers | Changing those settings, analytics events, notices to surcharge providers |

## Design

.NET builds and signs the message once and stores it. Rust's scheduler sends it and retries it.

```text
.NET, in one transaction:   payment or refund  +  signed message in events  +  task in process_tracker
Rust's scheduler:           finds the task, sends the stored message, and sends the same message again if that fails
```

- The message is saved together with the result it announces. Neither can exist without the other. Rust saves them separately and can lose an
  event if it stops in between.
- The message is stored as Rust stores its own: same format, HMAC-SHA512 signature, extra headers, and encryption with the merchant's key.
  Every retry has the same `event_id`, so a merchant can recognise a repeat.
- An event is recorded once per payment and type, by the same unique key that Rust uses.
- An event is recorded when an operation has a result. A call whose outcome is unknown sends nothing until it is known.
- .NET leaves the message empty, and Rust's scheduler builds it, in two cases: the merchant uses the Stripe-compatible format, or the merchant's
  extra headers cannot be read. A problem with a message never stops a payment from being saved.

## Alternatives

| Option | Why not |
|---|---|
| .NET stores only the event, and Rust's scheduler builds the message each time | Built first and dropped. Each retry got a new `event_id`, so a merchant could count one payment twice. States that passed within seconds were skipped |
| .NET also sends the first message | An HTTP client for addresses chosen by merchants, and more state to keep in step with Rust. Needed once Rust is retired |
| A message broker | New infrastructure for what two tables already do |

## Success criteria

| # | Criterion | Checked by |
|---|---|---|
| M1 | For the same payment, the merchant receives the same events with the same content as from Rust | Comparison with the real scheduler |
| M2 | The signature is valid for the merchant's key | Same |
| M3 | An event is recorded exactly when its result is, and once | Tests |
| M4 | A merchant without an address, or that did not choose the status, gets nothing | Tests |
| M5 | A failed delivery is sent again, unchanged | Real scheduler |

## Results, 2026-12-26

Measured with Rust's real scheduler and a local stub as the merchant and as Stripe. Never with real Stripe.

| # | Result |
|---|---|
| M1 | 13 scenarios, 23 messages, 0 unexplained differences with the native build. 22 differences are explained in `KnownDifferences.cs` |
| M2 | All 23 signatures are valid |
| M3, M4 | 12 new test cases pass. Tests fail when a check is removed (address, chosen status, in-flight status, shared transaction, unreadable headers) |
| M5 | After an answer of 500, the next try was due in 5 minutes. It was made due by hand, carried the same body, and completed the task |

| Also measured | Result |
|---|---|
| Delay after the API's answer, 12 payments | Rust: median 0.03 s. .NET: median 4.9 s, longest 6.0 s |
| API scenarios after this change | 35, with 0 unexplained differences, alone and in front of Rust |
| Speed of create and charge | 274 requests/s against 300 before, and 272 with a webhook address. The runs varied by more than that, so the cost is at most small |

One difference is deliberate. After an authorisation whose answer was lost, Rust announces `payment_processing`. .NET recovers the payment and
announces `payment_succeeded`.

## Risks

- **Seconds later than Rust.** The scheduler looks for work every 5 seconds by default (`loop_interval`).
- **Rust's scheduler must run**, both its producer and its consumer. It only looks back 30 minutes (`lower_fetch_limit`). After a longer
  stop, unsent messages have to be made due again. The README has the statement.
- **Messages in the Stripe-compatible format get a new id on each retry**, because Rust's scheduler builds them.
- **The format now exists twice.** An upstream change to the message or its encryption has to be repeated here. The comparison shows it.
