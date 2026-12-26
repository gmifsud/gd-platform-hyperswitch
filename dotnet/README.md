# Hyperswitch payments core on .NET

Card payments on Stripe (create, confirm, capture, cancel, retrieve, refund) and Stripe's webhooks for them, compatible with
the Rust router's API and PostgreSQL tables. Anything else is refused with status 501.

| Read | For |
|---|---|
| [docs/PRD.md](docs/PRD.md) | Scope, design, success criteria, known gaps |
| [docs/PRD-WEBHOOKS.md](docs/PRD-WEBHOOKS.md) | Webhooks, and recovery of payments whose outcome was lost |
| [docs/DECISIONS.md](docs/DECISIONS.md) | What was decided, and why |
| [docs/RESULTS.md](docs/RESULTS.md) | Parity and performance measurements |

## Layout

| Path | Contents |
|---|---|
| `src/Hyperswitch.Domain` | Statuses and money rules, free of I/O |
| `src/Hyperswitch.Application` | Payment, refund, webhook and recovery flows, and the ports they need |
| `src/Hyperswitch.Infrastructure` | PostgreSQL, Redis, encryption, connector service client |
| `src/Hyperswitch.Api` | HTTP endpoints, and the background check of unsettled payments |
| `tools/Hyperswitch.Parity` | Records both routers and compares them; also the benchmark |
| `tools/Hyperswitch.ProcessorStub` | Local stand-in for Stripe |

## Run

Needs the .NET 10 SDK, PostgreSQL with the router's migrations applied, Redis, and Juspay's connector service
(`grpc-server`, tag `2026.11.02.2`). From the repository root:

1. Create the ownership table: `psql "$DATABASE_URL" -f dotnet/db/001_payment_ownership.sql -f dotnet/db/002_reconciliation.sql`
2. Start the stub: `dotnet run --project dotnet/tools/Hyperswitch.ProcessorStub --urls http://localhost:12111`
3. Start the connector service from its own checkout. Its metrics port otherwise collides with the Rust router:
   `CS__METRICS__PORT=8001 CS__CONNECTORS__STRIPE__BASE_URL=http://localhost:12111/ grpc-server`
4. Start the .NET router: `ASPNETCORE_ENVIRONMENT=Development dotnet run --project dotnet/src/Hyperswitch.Api --urls http://localhost:8090`

`appsettings.Development.json` holds the development keys from `config/development.toml`. Elsewhere, set
`Router__Database`, `Router__Redis`, `Router__ConnectorService`, `Router__PublicUrl`, `Router__MasterEncryptionKey`
and `Router__ApiKeyHashKey` in the environment.

For a production build, `dotnet publish dotnet/src/Hyperswitch.Api -c Release -r linux-x64` compiles to a native
executable. It needs `clang`.

### Webhooks

Point Stripe at `/webhooks/{merchant_id}/{merchant_connector_id}`, and set `connector_webhook_details.merchant_secret` on the connector
account through the Rust admin API. Without a secret, every event is refused. Subscribe to `payment_intent.*` and `charge.refund.updated`.
Leave dispute events with the Rust router: .NET answers them with 501.

## Test

`dotnet test dotnet/tests/Hyperswitch.Tests` needs PostgreSQL (`HYPERSWITCH_TEST_DATABASE`, local by default).
Stop the .NET router first, because its background check would compete with the tests.

## Compare with Rust

```bash
# The Rust router needs its configuration service only to list experiments. The stub answers that.
ROUTER__CONNECTORS__STRIPE__BASE_URL=http://localhost:12111/ \
ROUTER__SUPERPOSITION__ENDPOINT=http://localhost:12111/superposition \
RUST_MIN_STACK=16777216 router -f config/development.toml

cd dotnet/tools/Hyperswitch.Parity
dotnet run -- setup                                          # merchant, key and connector, created through Rust
dotnet run -- record --out baseline.json                     # only to refresh the Rust baseline
dotnet run -- record --target http://localhost:8090 --out /tmp/dotnet.json
dotnet run -- diff --expected baseline.json --actual /tmp/dotnet.json
```

`diff` exits 1 on any difference that `KnownDifferences.cs` does not explain.
