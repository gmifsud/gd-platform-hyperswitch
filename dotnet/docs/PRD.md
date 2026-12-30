---
title: "PRD: Hyperswitch payments core on .NET"
type: prd
status: draft-for-review
created: 2026-12-26
baseline: juspay/hyperswitch 2026.11.03.0 (7e68e52)
tags: [hyperswitch, dotnet, prd]
---

# PRD: Hyperswitch payments core on .NET

## 1. Problem

The goal is to run Hyperswitch on .NET. The Rust codebase is about 1.1M lines in 41 crates, of which
`router` is 438k and `hyperswitch_connectors` 355k. Upstream ships continuously. A big-bang rewrite
would chase a moving target and could not be verified until the end.

## 2. Approach

Strangler Fig: a .NET service sits beside the Rust router, on the same PostgreSQL schema, and takes
over the v1 API one flow at a time. A flow moves only when a parity harness shows that it behaves
like the pinned Rust router.

```text
             merchant
                |
          reverse proxy            routes by flow, and by which side owns the payment
           /         \
   Rust router     .NET core
      |    \       /    |
      |   PostgreSQL    |          same schema; .NET adds only its own "dotnet" schema
      |                 |
      +--- connector service (gRPC, Juspay, Apache-2.0) --- payment processors
```

**Connectors are not ported.** The router already calls Juspay's connector service over gRPC. The
pinned router maps credentials for 100+ connectors to it and serves 38 through it exclusively. .NET
consumes the same contract. This removes the largest avoidable block of work.

## 3. Users and success criteria

Users are merchants' servers on the v1 API, and the engineers who run the platform.

| # | Criterion for the first slice | Check |
|---|---|---|
| S1 | Same HTTP status and same in-scope response fields as Rust for every scenario | Parity harness |
| S2 | Same persisted intent, attempt and refund state | Parity harness, database comparison |
| S3 | The processor sees the same operations, amounts and currency | Parity harness, processor stub log |
| S4 | A merchant and API key created through Rust work in .NET unchanged | Harness set-up path |
| S5 | Two concurrent captures or refunds never move money twice | Concurrency test |
| S6 | An out-of-scope request is refused, never partly honoured | Tests |
| S7 | Performance holds up against Rust: p50, p99, throughput and memory under the same load | Load comparison, section 9 |

## 4. Scope of the first slice

In scope: v1 card payment, no 3DS, one connector (Stripe), PostgreSQL storage.

| Endpoint | Behaviour |
|---|---|
| `POST /payments` | Create, with `confirm` true or false |
| `POST /payments/{id}/confirm` | Card supplied at confirm |
| `POST /payments/{id}/capture` | Manual capture, full and partial |
| `POST /payments/{id}/cancel` | Void before capture |
| `GET /payments/{id}` | Retrieve, with `force_sync` |
| `POST /refunds`, `GET /refunds/{id}` | Full and partial refund, retrieve |

Non-goals for the slice: 3DS, wallets, mandates, saved cards and the card vault, routing rules,
webhooks, payouts, disputes, subscriptions, analytics, the dashboard, the scheduler, v2 APIs, the
Redis KV storage mode, multi-tenancy and the external key manager. Merchant onboarding stays on Rust.

Anti-goals:

- A second connector library in .NET.
- Silently dropping a request field. In payments that means charging on terms nobody agreed.
- Two implementations writing to the same payment.

## 5. Design

Dependencies point inwards. The domain has no I/O.

| Project | Responsibility |
|---|---|
| `Hyperswitch.Domain` | Money, statuses, transition rules, capture and refund arithmetic |
| `Hyperswitch.Application` | Use cases and the ports they need |
| `Hyperswitch.Infrastructure` | PostgreSQL, field encryption, API key check, Redis lock, gRPC connector client |
| `Hyperswitch.Api` | HTTP contract, authentication, error mapping |
| `Hyperswitch.Parity` | Runs scenarios against both routers and compares them |

**State.** A payment is a pair (intent status, attempt status). The attempt status drives; the intent
status is a total function of it, `f: AttemptStatus -> IntentStatus` (29 to 17 values, in
`crates/common_enums/src/transformers.rs`). The port keeps that function exhaustive and tests every value.

**Timing and races.** Each mutating request holds the Redis lock that Rust uses for a payment (same key
format, 180 s expiry). A lock with an expiry is not mutual exclusion on its own, because a paused holder
can outlive it. So each status write is also a compare-and-set on the previous status, and a refund is
recorded before the processor call while the intent row is locked, so refund totals cannot be overspent.

**Unknown outcomes.** If the processor call times out, the result is unknown, not failed. The payment
stays `processing` and is never retried automatically. A capture or void is then settled by `force_sync`.
An authorisation that timed out cannot be, see section 10.

**Ownership.** Payments created by .NET are recorded in `dotnet.payment_ownership`. .NET refuses to
change a payment that it does not own.

## 6. Build plan

1. Baseline: build the pinned Rust router, run it against a processor stub, record its behaviour.
2. Data layer: schema access, encryption, API keys, lock.
3. The slice in section 4, until S1 to S6 pass.
4. Decide on expansion with the measured cost.

## 7. Risks

| Risk | Severity | Response |
|---|---|---|
| Upstream schema or contract drift | High | Baseline is pinned; re-run the harness for each upgrade |
| Double charge during coexistence | Critical | Ownership table, lock, compare-and-set |
| Card data brings .NET into PCI DSS scope | High | No card number or CVC in logs or the database; needs a formal assessment before production |
| The connector service lacks a needed connector | Medium | Check required connectors before each expansion |
| Behaviour the harness does not exercise | High | Criteria claim parity only for the listed scenarios |

## 8. Assumptions awaiting confirmation

Not stated by the owner, so treated as unknown: an existing live instance or data, connector sandbox
credentials, .NET coding standards, a deadline. None blocks the first slice.

## 9. Performance

Requirement from the owner, 2026-12-26: keep the performance that Rust was chosen for.

**Method.** The same closed-loop load (a fixed number of callers, each waiting for its answer), machine, PostgreSQL, Redis and processor stub for both routers, one at a
time. Both use optimised builds (Rust with the `release-fast` profile, which omits link-time optimisation) and PostgreSQL storage, which is the router's default
(`MerchantStorageScheme::PostgresOnly`). Redis-first storage is opt-in per merchant and would be compared separately.
The processor stub answers immediately, so the result shows router overhead, not processor latency.

**Design constraints that keep the options open.** No reflection-based data access or serialisation in the
service, so that Native AOT remains possible. The measurements chose Native AOT: see [RESULTS.md](RESULTS.md).

No absolute target is set, because figures from a shared 4-core container do not predict production.

## 10. Known gaps

| Gap | Severity | What closes it |
|---|---|---|
| If the processor never received an authorisation that timed out, no webhook comes and the payment stays `processing`. It is logged as an error | Medium | A search by the `order_id` metadata, which the connector service does not offer. See [PRD-WEBHOOKS.md](PRD-WEBHOOKS.md) |
| .NET does not handle disputes. It passes them to Rust, which stores them | Low | Port disputes |
| Rust still does not read `dotnet.payment_ownership`. Requests that reach it without passing through .NET can act on a .NET payment | Medium | The load balancer must send `/payments`, `/refunds` and `/webhooks` to .NET. See [PRD-ROUTING.md](PRD-ROUTING.md) |
| Merchants hear about .NET payments about 5 seconds later than from Rust, and only while Rust's scheduler runs | Medium | See [PRD-MERCHANT-WEBHOOKS.md](PRD-MERCHANT-WEBHOOKS.md) |
| .NET sends no analytics events to Kafka. With `analytics.source = "clickhouse"`, the dashboard does not count .NET payments. With `"sqlx"`, the value in the configuration files here, it reads PostgreSQL and does count them (checked 2026-12-30) | High with ClickHouse, otherwise none | Port the events before moving a merchant on an installation that uses ClickHouse |
| Raw card numbers were never sent to Stripe. The test account refuses them, so test tokens replaced them on the way. See [RESULTS.md](RESULTS.md#on-a-stripe-test-account) | Medium | Ask Stripe to allow raw card data on the test account, then repeat the run |
| Stripe's events were fetched from its API and delivered locally with our own signature. Stripe has not called `/webhooks` itself | Medium | A public test address registered with Stripe |
| A partly captured payment that is cancelled becomes `cancelled` in Rust, with no call to the processor. .NET refuses instead | Medium | Refusal confirmed by the owner, 2026-12-26. Worth reporting upstream |
