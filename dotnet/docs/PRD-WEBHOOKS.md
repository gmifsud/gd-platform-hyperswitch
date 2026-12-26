---
title: "PRD: processor webhooks and recovery"
type: prd
status: draft-for-review
created: 2026-12-26
baseline: juspay/hyperswitch 2026.11.03.0 (7e68e52)
tags: [hyperswitch, dotnet, prd, webhooks]
---

# PRD: processor webhooks and recovery

## Problem

When a call to the processor times out, the money may have moved. .NET then keeps the payment `processing`, which is safe but has
no way out: an authorisation that timed out has no processor transaction id, so there is nothing to ask the processor about. The
router also never hears about changes made outside it, such as an authorisation that expired or was captured in the Stripe dashboard.

## Scope

| In | Out |
|---|---|
| `POST /webhooks/{merchant_id}/{connector}` for Stripe payment and refund events | Disputes, mandates, payouts, other processors |
| Finding the transaction of a timed-out authorisation from its webhook | Webhooks sent to the merchant (a later step) |
| Checking unsettled payments and refunds in the background | Payments that Rust owns |

## Design

A verified webhook says **which** payment or refund to look at. The processor's own API says **what happened** to it.

```text
Stripe ── signed event ──> .NET ── verify, parse ──> connector service
                             |
                   find payment by attempt id, else by transaction id
                             |
                   lock, save the transaction id if it is missing
                             |
                   ask the processor for the current status, save it

background check ── payments still unsettled after 5 minutes ──> same path
```

Events can arrive twice, late or out of order. Because the status always comes from a fresh read, none of these can move a payment to an
outdated status, and a replayed event does nothing. The cost is one processor call per event that concerns an unsettled payment.

**Background check.** `dotnet.payment_ownership` gets a `next_check_at` column. It is set in the same transaction that sends a payment or refund
to the processor, and cleared when it settles. Checks are spaced further apart as the payment ages. Several instances can run it at
once, because each claims its rows. A payment with no transaction id cannot be checked, so it is logged as an error until its webhook arrives.

## Success criteria

| # | Criterion | Checked by |
|---|---|---|
| W1 | An authorisation whose answer was lost ends in the right status after its webhook | Parity scenario |
| W2 | A capture, void or refund whose answer was lost settles with no webhook and no merchant call | Test |
| W3 | Duplicate, late and out-of-order events change nothing | Tests |
| W4 | An event with a wrong, missing or foreign signature changes nothing | Tests, parity scenario |
| W5 | A webhook that races the original answer never loses the charge or reports an error for it | Test |
| W6 | Every difference from Rust is listed with a reason | Parity harness |

## Risks

- If Stripe never received the authorisation, no webhook comes, and the payment stays `processing`. The connector service cannot search
  Stripe by our reference, and failing the payment on a guess could hide a charge. It is logged for a person to resolve.
- Stripe retries a failed delivery for up to three days, then gives up. The background check covers what has a transaction id.

## Results, 2026-12-26

- 35 scenarios (11 new) against the Rust router, with no unexplained difference. Run on the JIT and the Native AOT build, against a Stripe stub and never Stripe itself.
- **Rust cannot recover a lost authorisation.** It answers the webhook with 500 ("Missing connector transaction ID"), and the payment stays
  `processing`. .NET takes the id from the webhook, and the payment continues. This is worth reporting upstream.
- 56 tests pass (13 new). Five guards were removed in a copy: the re-read after a lost update, the check for a different transaction, saving the
  transaction before the sync, the refund status guard, and the claim. The matching test failed for each.
- With the connector service stopped during a capture, the native build found out by itself that the capture had never happened, and set the
  payment back to `requires_capture`. The check was made due by hand, instead of waiting five minutes.
- Speed against the previous build, median of five rounds of 4 s each with 16 callers, in requests per second:

  | Request | Before | Now | Change |
  |---|---|---|---|
  | Create, no processor | 1,978 | 1,945 | -2% |
  | Retrieve | 2,528 | 2,362 | -7% |
  | Create and charge | 458 | 407 | -11% |

  Rounds of the same build varied by up to 30%, so the size of the change is uncertain. Rust was not measured again. In [RESULTS.md](RESULTS.md) it
  reached 240, 459 and 112.
