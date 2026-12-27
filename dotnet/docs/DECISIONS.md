---
title: "Decision log: Hyperswitch on .NET"
type: decision-log
status: active
created: 2026-12-26
tags: [hyperswitch, dotnet, decisions]
---

# Decision log

Taken on G's instruction of 2026-12-26 to "take the recommended decisions" and review later.

| # | Decision | Why | Rejected | Cost to reverse |
|---|---|---|---|---|
| 1 | Replace incrementally, not by full rewrite | Verifiable at each step while upstream moves | Big-bang port of 1.1M lines | Low |
| 2 | Use Juspay's connector service for processors | Already the router's own direction; Apache-2.0; avoids 355k lines | Port connectors to C# | Medium, isolated behind one port |
| 3 | Share the PostgreSQL schema | Merchants, keys and data keep working; no migration | Separate database with sync | High once live |
| 4 | v1 API first | It is the default build feature of the router | v2 | Medium |
| 5 | Stripe as the first connector, against a local stub | Supports authorise, capture, void and refund. The built-in dummy connector has no separate capture. Needs no credentials | Dummy connector | Low |
| 6 | The baseline is the real Rust router, built from this commit | Observed behaviour beats reading code | Hand-written expectations | Low |
| 7 | .NET 10 | Current long-term support release | .NET 8 | Low |
| 8 | Raw Npgsql, not EF Core or Dapper | Compare-and-set updates and row locks must be explicit; the schema is owned by Diesel migrations; both alternatives rely on runtime code generation, which works against Native AOT | EF Core, Dapper | Medium |
| 9 | Refuse unsupported request fields | Ignoring one could charge on the wrong terms | Accept and ignore | Low |
| 10 | PRD drafted and slice started without waiting for sign-off | G asked for recommended decisions and a later review. The work was on a branch and unmerged at the time. G has since merged it in PR 1 and PR 2 | Wait for sign-off | Low |
| 11 | Performance parity is a success criterion (S7) | Owner requirement, 2026-12-26 | Functional parity only | Low |
| 12 | Source-generated JSON; JIT or Native AOT decided by benchmark | Keeps both open at little cost | Commit to AOT now | Low |
| 13 | Refuse to cancel a partly captured payment | Rust answers 200 and marks it `cancelled` although the money was taken (scenario `cancel-after-partial-capture`). Confirmed by G, 2026-12-26 | Copy Rust | Low, one rule |
| 14 | Answer 409 when a payment is locked by another request | Rust answers 422 with a message about webhooks | Copy Rust | Low |
| 15 | Create a processor customer for each payment, as Rust does | Parity. It is an extra processor call per payment, so worth questioning later | Skip it | Low |
| 16 | Answer 503 and leave the payment confirmable when the connector service is down | Nothing has been charged at that point | Leave it `processing` | Low |
| 17 | Publish with Native AOT | Half the memory of the JIT build (about 60 against 140 MiB) and less CPU, with the same parity result ([RESULTS.md](RESULTS.md)) | JIT | Low, one build property. Later libraries must support AOT |
| 18 | Take the status from the processor, not from the webhook | Repeated, late and replayed events cannot set an old status | Trust the event, as Rust does. Saves one processor call | Low |
| 19 | Refuse webhooks that fail verification, or have no secret to check against | An unverified event could tie a payment to somebody else's transaction | Ask the processor under a rate limit, as Rust does | Low |
| 20 | Answer 501 to events that .NET cannot handle, such as disputes | Accepting one would make Stripe drop it | Accept and ignore | Low |
| 21 | Never fail a payment on a guess when its transaction is unknown | It could hide a charge. A person has to look | Fail it after a time limit | Low |
| 22 | Keep the schedule of the background check in `dotnet.payment_ownership` | No change to Rust's tables, and it is saved together with the payment | Rust's `process_tracker` table, which its scheduler would also pick up | Low |
| 23 | .NET passes to Rust what it does not own, instead of a separate proxy | Only .NET knows what it supports. A proxy would repeat its checks and add a hop to every payment | Separate proxy | Medium: Rust's payment traffic depends on .NET |
| 24 | Create without confirm goes to Rust | It may be confirmed later in a way .NET does not support, and a payment cannot change owner | Take it and refuse the confirmation | Low |
| 25 | Roll out merchant by merchant, in a table | Turning it off takes one statement and no restart | A percentage of traffic, a setting | Low |
| 26 | Disputes go to Rust, also for .NET's payments (replaces 20 when a Rust router is set) | Rust accepts only signed ones and does not change the payment's status | Refuse with 501 | Low |
| 27 | .NET stores the signed message, and Rust's scheduler sends it | A result and its message are saved together. No second sender to run | Send from .NET. Needed once Rust is retired | Low |
| 28 | Build the message in .NET, not in the scheduler | Built the other way first: each retry got a new `event_id`, so merchants could count a payment twice | The scheduler builds it. Kept only for the Stripe-compatible format | Low |
| 29 | Accept about 5 seconds of delay | Webhooks are asynchronous anyway, and the interval is a scheduler setting | Send the first message at once, as Rust does | Low |
| 30 | On the test account, swap test cards for Stripe's test tokens in the stub | Stripe refuses raw card numbers, and the routers stay unchanged | Ask Stripe for raw card access. Still needed to test that path | Low |
| 31 | The stub refuses to start unless Stripe says the key is in test mode | A live key would move real money | Trust the key's prefix. Not possible when a proxy adds the key | Low |
| 32 | A later answer without charge details does not erase saved ones | Stripe leaves them out of some answers | Overwrite with null | Low |
