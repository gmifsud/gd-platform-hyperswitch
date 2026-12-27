---
title: "Results: first .NET slice against the Rust router"
type: results
status: for-review
created: 2026-12-26
baseline: juspay/hyperswitch 2026.11.03.0 (7e68e52)
tags: [hyperswitch, dotnet, performance, results]
---

# Results: first .NET slice against the Rust router

## Verdict

- **Behaviour:** matches Rust over 35 scenarios, apart from the listed differences, against a stub and [on a Stripe test account](#on-a-stripe-test-account).
- **Performance:** requirement S7 is met for this slice, with a wide margin on this machine.
- **What this does not show:** that .NET is faster than Rust. The .NET router does much less work per request, and part of
  Rust's cost is an avoidable copy (see [Why Rust costs more here](#why-rust-costs-more-here)).
- **Recommendation:** continue flow by flow, and close the three safety gaps before adding any connector.

## On a Stripe test account

Run on 2026-12-27 with the native build. Both routers ran the same 35 scenarios (122 steps) against `api.stripe.com` in test mode.

**Every status and amount matches, and no difference is unexplained.** The 198 accepted ones are listed with their reasons in `KnownDifferences.cs`.

The first run found details that .NET dropped and the stub had never sent. All are fixed, and the stub now sends them too:

| Detail | Before | Now |
|---|---|---|
| Card checks (CVC, address) | Missing | Saved and returned |
| Network transaction id | Missing | Saved and returned |
| Extended authorisation and overcapture flags | Missing | Saved and returned |
| Issuer's decline code and advice code | Missing | Saved and returned |

What this run does not show:

- **Raw card numbers.** Stripe refuses them on this account. The stub sits between the router and Stripe and swaps the test card for Stripe's
  matching test token. Everything else in the request is unchanged.
- **Webhooks sent by Stripe.** The events are Stripe's own, read from its API, but the test tool signs and delivers them.
- **Lost answers.** The request reaches Stripe, and the stub then drops the answer. When Stripe raises no matching event within
  10 seconds, the current object is delivered instead.

## Performance

Medians. The .NET figures for CPU and memory include Juspay's connector service, which runs as a separate process.

### 16 callers

| Request | Router | Req/s | p50 ms | p99 ms | CPU ms per request | Memory MiB |
|---|---|---|---|---|---|---|
| Create, no processor | Rust | 240 | 66 | 100 | 12.4 | 251 |
| | Rust with mimalloc | 330 | 48 | 77 | 7.7 | 269 |
| | .NET, JIT | 1,865 | 8.2 | 17 | 0.73 | 232 |
| | .NET, Native AOT | 2,511 | 6.2 | 11 | 0.30 | 175 |
| Retrieve | Rust | 459 | 34 | 56 | 7.1 | 256 |
| | Rust with mimalloc | 623 | 25 | 42 | 4.8 | 274 |
| | .NET, JIT | 2,772 | 5.5 | 11 | 0.21 | 229 |
| | .NET, Native AOT | 2,862 | 5.4 | 10 | 0.20 | 175 |
| Create and charge | Rust | 112 | 140 | 214 | 25.6 | 272 |
| | Rust with mimalloc | 149 | 106 | 153 | 17.6 | 300 |
| | .NET, JIT | 535 | 29 | 47 | 3.1 | 249 |
| | .NET, Native AOT | 532 | 29 | 47 | 2.9 | 173 |

### One caller

| Request | Router | p50 ms | p99 ms | CPU ms per request |
|---|---|---|---|---|
| Create, no processor | Rust | 19 | 24 | 14.0 |
| | .NET, Native AOT | 2.8 | 5.2 | 1.6 |
| Retrieve | Rust | 9.9 | 13 | 8.1 |
| | .NET, Native AOT | 1.9 | 3.1 | 0.9 |
| Create and charge | Rust | 34 | 42 | 29.1 |
| | .NET, Native AOT | 11 | 15 | 7.4 |

No request failed in any run.

### JIT or Native AOT

Native AOT (decision 17). The router process alone uses about 60 MiB, against about 140 MiB with the JIT, and a create costs less
than half the CPU. Retrieve and charge are level. The parity result is identical on both builds.

## Why Rust costs more here

1. **It does more.** Routing rules, blocklist, events, webhooks, client sessions, feature flags and dispute lookups
   are not in the .NET slice. Each one that is ported will use up some of the margin.
2. **It copies its whole configuration while serving requests.** `SessionState::conf()` and `AppState::conf()`
   (`crates/router/src/routes/app.rs`, lines 272 and 418) return `self.conf.as_ref().to_owned()`, a deep copy of `Settings`,
   which includes the required-field tables for every payment method. API-key authentication calls it. In a profile of
   retrieve requests, 25% of samples were inside making or freeing that copy.
   The profile used an unoptimised build, so the share in an optimised one is not known.
3. **It allocates heavily.** Loading mimalloc instead of the system allocator raised its throughput by about a third.
   The router has an optional `mimalloc` feature, which the release image does not turn on by default.

This matters for the decision to convert. Returning a shared reference from `conf()` looks like a small upstream fix, and it would
narrow the gap. Performance is therefore not a reason to leave Rust. The result shows only that leaving does not cost performance.

Not the cause: removing the feature-flag overrides from the seed configuration made no measurable difference.

## Method

- Closed loop: a fixed number of callers, each waiting for its answer. One router at a time.
- One 4-core container ran the router, PostgreSQL, Redis, the processor stub and the load generator. Compare the
  figures with each other, not with production.
- 16 callers: 5 rounds of 5 to 6 seconds for .NET and Rust, 2 rounds for Rust with mimalloc. One caller: 2 rounds of 4 seconds.
- Database pool of 50 for both. Development configuration, logs at warning level.
- The stub answers at once, so the figures show router overhead and not processor latency.
- CPU time comes from `/proc`, for the router process, plus the connector service for .NET.
- To repeat: `dotnet run -c Release --project dotnet/tools/Hyperswitch.Parity -- bench --target URL --pids PID[,PID] --seconds 6 --callers 16`.

### Limits

- Rust was built with the repository's `release-fast` profile: optimised, but without link-time optimisation, which the production
  image uses. A production build should be somewhat faster. How much was not measured.
- The runs are short, so p99 is noisy. In one .NET round the charge p99 reached 86 ms.
- Nothing here tests long runs, a slow processor, a database under pressure or more than one instance.

## Recommended next step

| Rank | Option | Assessment |
|---|---|---|
| 1 | **Continue flow by flow** | The method works: the harness finds differences, and there is performance to spare |
| 2 | Narrow the scope to this slice | Sensible if only card payments on Stripe are needed. The same three gaps must still be closed |
| 3 | Stop | Right if the reason for converting was speed. Fixing Rust's configuration copy would be far cheaper |

If work continues, this order closes the high-severity gaps in [PRD section 10](PRD.md#10-known-gaps) first:

1. **Processor webhooks and recovery of unknown outcomes**, so a timed-out authorisation cannot stay `processing`.
2. **The routing layer** that sends each payment to the router that owns it.
3. **Outgoing webhooks and events** for payments that .NET owns.
4. **The same scenarios on a Stripe test account.**

All four are done. The next step is more connectors.
