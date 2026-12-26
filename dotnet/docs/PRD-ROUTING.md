---
title: "PRD: routing each payment to Rust or .NET"
type: prd
status: draft-for-review
created: 2026-12-26
baseline: juspay/hyperswitch 2026.11.03.0 (7e68e52)
tags: [hyperswitch, dotnet, prd, routing]
---

# PRD: routing each payment to Rust or .NET

## Problem

Both routers read and write the same payment tables. Rust does not know which payments .NET owns, and could capture, cancel or refund one of
them at the same time as .NET. Merchants also send requests that .NET does not support, and today it answers those with 501.

## Scope

| In | Out |
|---|---|
| Everything under `/payments`, `/refunds` and `/webhooks` | Other addresses, which the load balancer sends straight to Rust |
| Choosing which merchants use .NET, and turning that off again | Moving a payment from one router to the other |

## Design

.NET answers what it owns and passes everything else to Rust, unchanged. One rule decides:

> **A request goes to Rust only if .NET has recorded nothing for it and does not own any payment or refund it names.**

```text
load balancer ── /payments, /refunds, /webhooks ──> .NET ── not ours ──> Rust
             └── everything else ─────────────────────────────────────> Rust
```

| Request | .NET takes it when | Otherwise |
|---|---|---|
| Create a payment | The merchant is rolled out, the request also confirms, .NET supports every field, and the only card connector is Stripe | Rust |
| Act on or read a payment or refund | .NET owns it. If .NET cannot do what is asked, the answer is an error and never Rust | Rust |
| Webhook | It is about a payment or refund that .NET owns, and it is not a dispute | Rust |

- **Ownership is checked only when .NET cannot serve a request**, so a request that .NET serves pays nothing extra for it.
- **Create without confirm goes to Rust.** The customer's browser may confirm it later with a publishable key, a wallet or 3DS. .NET supports none
  of these, and a payment cannot change owner.
- **Disputes go to Rust**, also for payments that .NET owns. Rust accepts only signed dispute events and keeps them in a table of their own.
- **Unknown callers.** A publishable key or a dashboard login tells .NET nothing about the merchant. Such a request goes to Rust unless any
  merchant's .NET payment has the id it names.
- **Roll-out** is a row per merchant in `dotnet.merchant_rollout`. Deleting the row sends new payments to Rust at once. Existing payments stay
  with .NET until they are finished.
- Without the `Router:RustRouter` setting, .NET behaves as before and passes nothing on.

## Alternatives

| Option | Why not |
|---|---|
| A separate proxy in front of both | It cannot tell which requests .NET supports without repeating .NET's checks, and it adds a hop for every payment |
| Rules in the load balancer only | It cannot look up who owns a payment |
| Teaching Rust about ownership | A change to upstream code in every flow, to be merged again with each release |

## Success criteria

| # | Criterion | Checked by |
|---|---|---|
| R1 | For a merchant that is not rolled out, answers through .NET equal Rust's | Parity scenarios through .NET, no differences |
| R2 | For a merchant that is rolled out, no difference beyond those already accepted | Parity scenarios through .NET |
| R3 | Rust never receives a request that names a payment .NET owns, disputes excepted | Tests |
| R4 | A create reaches one router only | Tests |
| R5 | A request that .NET serves is not measurably slower | Benchmark |

## Risks

- Payment traffic for Rust now depends on .NET. The load balancer must be able to send these addresses straight to Rust. That is safe only while .NET owns
  no unfinished payment.
- Webhooks to merchants need Rust's scheduler. See [PRD-MERCHANT-WEBHOOKS.md](PRD-MERCHANT-WEBHOOKS.md).
- Rust's Stripe-compatible API (`/vs/v1`), `/relay` and its admin tools do not pass through .NET.

## Results, 2026-12-26

Run with the real Rust router behind .NET, on the JIT and the Native AOT build, against a Stripe stub and never Stripe itself.

| Merchant | Payments .NET took | 35 scenarios against Rust's baseline |
|---|---|---|
| Not rolled out | 0 | No unexplained difference. One accepted: a field that Rust fills in shortly after a refund |
| Rolled out | 22 | No unexplained difference. 159 accepted ones, all listed with a reason |

- 93 tests pass (37 new). Six guards were removed in a copy, and the matching tests failed for each.
- A dispute that was opened and lost on a .NET payment was stored by Rust. The payment stayed `succeeded`. A forged one got 401.
- **Cost for payments that .NET serves:** create and charge 323 against 336 requests per second, retrieve 2,042 against 2,015 (medians of three rounds
  of 3 s, 16 callers). The difference is smaller than the variation between rounds.
- **Cost for payments that Rust serves:** about 5 ms on one retrieve at a time (41 ms to 45 ms, Rust debug build).
