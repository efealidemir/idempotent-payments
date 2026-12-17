# Idempotent Payments API (.NET)

[![CI](https://github.com/efealidemir/idempotent-payments/actions/workflows/ci.yml/badge.svg)](https://github.com/efealidemir/idempotent-payments/actions/workflows/ci.yml)

A small payment-processing service that shows how to accept payment requests **exactly once**, even when clients retry, the network fails or messages are delivered twice.

> Status: CI builds the solution on .NET 8 and runs the unit tests and the integration tests against real SQL Server and RabbitMQ (Testcontainers). The `docker compose up` path itself has not been run end to end yet.

## Why this project

Payment APIs have to survive retries: a mobile client times out and sends the same request again, a message broker redelivers a message, two instances race on the same request. This repo demonstrates the patterns that keep money movements correct in that world:

- **Idempotency keys** on the HTTP API (`Idempotency-Key` header, scoped per merchant, request hash checked), valid for 24 hours and then cleaned up, with **Redis** as a fast lookup cache that the API can live without.
- **Transactional outbox**: the payment row and the "payment created" event are saved in the same database transaction, then published to RabbitMQ by a background service.
- **Idempotent consumer**: the worker records every processed message id, so a redelivered message changes nothing.
- **Retries with exponential backoff** on the publisher side (2 s, 4 s, 8 s ... capped at 5 min); at-least-once delivery end to end.
- **Retry then dead-letter** on the consumer side: unreadable messages go straight to `payments.events.dlq`; transient failures are retried 3 times (`x-retry-count` header) before being dead-lettered.
- **Refunds**: full and partial refunds, also idempotent; an optimistic-concurrency check makes it impossible to refund more than the payment, even when refunds arrive at the same time.
- **Observability**: structured JSON logs (Serilog), one correlation id followed from the HTTP request through the outbox and RabbitMQ to the worker, and liveness/readiness health checks for SQL Server and RabbitMQ.

## Architecture

```mermaid
flowchart LR
    C([Client]) -- "POST /payments<br/>Idempotency-Key<br/>X-Correlation-Id" --> API[Payments.Api]
    API -- "one transaction:<br/>Payments row + OutboxMessages row" --> DB[(SQL Server)]
    PUB["OutboxPublisher<br/>(background service)"] -- "polls unpublished rows,<br/>backoff on failure" --> DB
    PUB -- "publish + confirm<br/>MessageId, CorrelationId" --> Q[[RabbitMQ<br/>payments.events]]
    Q -- deliver --> W[Payments.Worker]
    Q -. "unreadable or 3 failed retries" .-> DLQ[[payments.events.dlq]]
    W -- "skip if MessageId already processed;<br/>status + ProcessedMessages in one transaction" --> DB
    W -- authorize --> BANK[Bank / acquirer<br/>simulated]
```

What happens when the same request arrives twice at the same moment:

```mermaid
sequenceDiagram
    participant A as Request A
    participant B as Request B (retry)
    participant DB as SQL Server
    A->>DB: key exists? no
    B->>DB: key exists? no
    A->>DB: INSERT payment + outbox
    B->>DB: INSERT payment + outbox
    DB-->>A: committed
    DB-->>B: unique index violation
    B->>DB: read the winner's row
    B-->>B: same body → 200 + same payment (Idempotent-Replayed)<br/>different body → 422
```

| Project | Role |
| --- | --- |
| `src/Payments.Core` | Domain model, EF Core `PaymentsDbContext`, `PaymentService` (idempotency logic), RabbitMQ helpers |
| `src/Payments.Api` | Minimal API (`POST /payments`, `GET /payments/{id}`), outbox publisher |
| `src/Payments.Worker` | Consumer that authorizes payments idempotently |
| `tests/Payments.Tests` | Fast unit tests: idempotency rules, the concurrent-request race (on SQLite, which enforces the unique index), retry policy, correlation id, health checks |
| `tests/Payments.IntegrationTests` | The whole stack against real SQL Server and RabbitMQ in Docker (Testcontainers): end-to-end flow, retries, readiness, and the 1,000-request concurrency test |

Stack: .NET 8, ASP.NET Core minimal APIs, EF Core (SQL Server), RabbitMQ, Redis, Serilog, Docker Compose, xUnit, Testcontainers, GitHub Actions.

## Run it

```bash
docker compose up --build
```

Then:

```bash
curl -i -X POST http://localhost:8080/payments \
  -H "Content-Type: application/json" \
  -H "X-Merchant-Id: merchant-1" \
  -H "Idempotency-Key: 7f1c2a9e-0001" \
  -d '{"amount": 49.90, "currency": "EUR", "cardToken": "tok_visa_4242"}'
```

Send the same request again: you get the same payment back (`Idempotent-Replayed: true`), and no second payment is created. Send the same key with a different body: `422 Unprocessable Entity`.

RabbitMQ management UI: http://localhost:15672 (guest / guest).

## Refunds

Refund part or all of an authorized payment. The `Idempotency-Key` works as for payments: a retry returns the same refund.

```bash
curl -i -X POST http://localhost:8080/payments/{paymentId}/refunds \
  -H "Content-Type: application/json" \
  -H "X-Merchant-Id: merchant-1" \
  -H "Idempotency-Key: refund-0001" \
  -d '{"amount": 20.00, "reason": "damaged item"}'

curl http://localhost:8080/payments/{paymentId}/refunds -H "X-Merchant-Id: merchant-1"
```

| Response | When |
| --- | --- |
| `201 Created` | refund accepted, status `Pending`; the worker asks the bank and moves it to `Succeeded` or `Failed` |
| `200 OK` + `Idempotent-Replayed: true` | same key, same body: the existing refund |
| `404 Not Found` | no such payment for this merchant |
| `409 Conflict` | the payment is not refundable (`Pending` or `Declined`) |
| `422 Unprocessable Entity` | more than what is left to refund, or the key was used with a different body |

```mermaid
stateDiagram-v2
    [*] --> Pending: POST /payments
    Pending --> Authorized: bank accepts
    Pending --> Declined: bank refuses
    Authorized --> PartiallyRefunded: refund succeeds, money left
    PartiallyRefunded --> PartiallyRefunded: another partial refund
    Authorized --> Refunded: refund of the full amount
    PartiallyRefunded --> Refunded: refunds reach the full amount
```

In this demo an authorization is also the capture: there is no separate capture step. A refund always uses the payment's currency. The simulated bank refuses refunds to the test card `tok_refund_declined`; the refund then ends `Failed` and the amount can be refunded again.

## Idempotency key lifetime and Redis

A key protects against duplicates for **24 hours** (configurable). After that it expires: the same key starts a new request, and the payment created earlier stays untouched. This is how Stripe and Adyen behave, and it keeps the key table from growing forever.

```mermaid
flowchart LR
    R([Request with key]) --> C{Redis has<br/>a live record?}
    C -- yes --> REPLAY[Replay: same payment<br/>or 422 if body differs]
    C -- "no, or Redis down" --> D{SQL Server has<br/>a live record?}
    D -- yes --> CACHE[Put it in Redis] --> REPLAY
    D -- expired --> DEL[Delete it] --> NEW
    D -- no --> NEW[Insert payment + key record<br/>in one transaction]
    NEW -- unique index violation --> D
```

- Keys live in their own `IdempotencyRecords` table with a unique index on `(Scope, MerchantId, Key)`; `Scope` separates payment keys from refund keys. The record stores the request hash and the id of the payment or refund it produced.
- **SQL Server is the source of truth, Redis only a cache.** A new record is written to Redis after the transaction commits, with the time it has left as its TTL. A retry is answered from Redis without a key lookup in SQL Server.
- **If Redis is down or slow, nothing breaks**: lookups fall back to SQL Server, a warning is logged, and `/health/ready` reports Redis as `Degraded` (still HTTP 200), so the load balancer keeps sending traffic.
- Expired keys are ignored on lookup (even if Redis still holds them) and deleted in the background by `IdempotencyKeyCleanupService`.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Idempotency:KeyLifetime` | `1.00:00:00` (24 h) | how long a key protects against duplicates |
| `Idempotency:CleanupInterval` | `00:10:00` | how often expired keys are deleted |
| `Redis:Configuration` | not set | StackExchange.Redis connection string; leave it empty to run without Redis |

`docker compose up` starts Redis with short timeouts (`connectTimeout=1000,syncTimeout=500,asyncTimeout=500`), so an unreachable Redis costs at most half a second before the database answers.

## Observability

**Correlation id.** Send `X-Correlation-Id: my-trace-1` with a request (or let the API create one; it is returned in the response header). The id is stored on the outbox row, copied to the RabbitMQ message's `correlation_id` property and pushed into the worker's log context, so one search finds every log line of one payment across both services:

```bash
docker compose logs api worker | grep '"CorrelationId":"my-trace-1"'
```

Unsafe values (spaces, line breaks, longer than 64 characters) are replaced with a new id, so a client cannot inject fake log lines.

**Logs.** Both services write one JSON event per line to stdout (Serilog compact format), with `Service`, `CorrelationId` and, in the worker, `MessageId` on every line. Ship stdout to Seq, Elastic or Datadog without changing code. Levels are set in the `Serilog` section of `appsettings.json`.

**Health checks.**

| Endpoint | Checks | Use it for |
| --- | --- | --- |
| `GET /health/live` | nothing: the process answers | liveness probe (restart if it fails) |
| `GET /health/ready` | SQL Server (EF Core) and RabbitMQ (connection + queue): `Unhealthy` if down. Redis, when configured: `Degraded` if down | readiness probe / load balancer (route traffic only on 200) |

`/health/ready` returns a JSON body naming the failing dependency, with `503` when one is down.

## Tests

```bash
dotnet test tests/Payments.Tests              # unit tests, no dependencies, a few seconds
dotnet test tests/Payments.IntegrationTests   # needs Docker running: starts SQL Server and RabbitMQ
dotnet test                                   # everything (what CI runs)
```

The integration tests start nothing by hand: Testcontainers launches SQL Server and RabbitMQ, the API runs in-process (`WebApplicationFactory`) and the worker as a hosted service, all wired with the same registrations as production.

| Integration test | What it proves |
| --- | --- |
| End to end | `POST` → outbox → RabbitMQ → worker → `Authorized`; the event is published once, keeps the request's correlation id and is processed once |
| Declined | an amount above the simulated bank limit ends `Declined` |
| Retry / key reuse | the same request returns the same payment with `Idempotent-Replayed: true`; a different body under the same key gets `422` |
| Readiness | `/health/ready` reports SQL Server, RabbitMQ and Redis healthy |
| Redis cache | a new payment key is stored in the real Redis |
| **1,000 concurrent retries** | 1,000 identical requests, 100 in flight at once: one `201`, 999 `200` with the same id, **one** payment row and **one** outbox event |
| **200 payments × 5 retries** | 1,000 interleaved requests: exactly 200 payments stored |
| Refund flow | partial then full refund through the worker: `PartiallyRefunded`, then `Refunded`; retry returns the same refund; over-refund `422`; declined payment `409`; bank refusal ends `Failed` and frees the amount |
| **50 concurrent refunds** | 50 different refunds of 10 EUR on a 100 EUR payment, 25 in flight: exactly 10 accepted, 40 `422`, never more than 100 EUR reserved |

The load tests print their throughput in the test output. They assert correctness, not speed: CI machines vary too much for timing assertions to mean anything.

## Roadmap

1. **Week 1 — make it run:** `dotnet build`, `docker compose up`, the two curl calls above work, tests pass in CI.
2. **Week 2 — robustness (done):** handle the unique-index race (two identical requests in parallel), publisher retry with exponential backoff, dead-letter queue for poison messages.
3. **Week 3 — observability (done):** structured logs (Serilog), correlation id from HTTP request to worker, health checks for SQL Server and RabbitMQ.
4. **Week 4 — integration and polish (done):** integration tests with Testcontainers, a load test showing no duplicates under 1,000 concurrent retries, an architecture diagram, and a short write-up of the design decisions in this README.

Optional later: webhook notifications to merchants with signed payloads, deployment to Azure Container Apps.

## Design decisions

**Why a unique index, not a lock or a cache check.** The "does this key exist?" check alone cannot stop duplicates: two requests can pass it at the same moment. A distributed lock (Redis) would work but adds a dependency that can fail on its own. The database already has to store the payment, so a unique index on the idempotency record `(Scope, MerchantId, Key)`, inserted in the same transaction as the payment, makes the insert itself the arbiter: exactly one wins, every time, and the loser reads the winner's row. The 1,000-request test exercises this against real SQL Server.

**Why a transactional outbox, not "save then publish".** Saving the payment and then publishing to RabbitMQ are two systems: a crash between them loses the event, and publishing first can announce a payment that was never stored. Writing the event to an `OutboxMessages` table in the same transaction as the payment makes both happen or neither. A background publisher sends it later, with publisher confirms and exponential backoff.

**Why at-least-once plus an idempotent consumer, not exactly-once delivery.** Brokers redeliver: after a crash, a network blip or a retry. Instead of trying to prevent duplicates in transit, the worker records each processed `MessageId` in the same transaction as the status change, so a second delivery changes nothing. On a transient failure the message is republished *before* the original is acknowledged: a crash can then cause a duplicate, which is harmless, but never a loss.

**Why optimistic concurrency for refunds.** Two refunds of 60 on a 100 EUR payment are each valid alone; together they are not. Each refund reserves its amount on the payment row, and the row carries a `Version` that every change increments. If another refund committed in between, our `UPDATE ... WHERE Version = @read` touches no row, EF Core raises a concurrency conflict, and the request starts over with fresh numbers: it either still fits or gets `422`. No lock is held while the client waits, and the 50-refund test checks the invariant against real SQL Server. The amount is reserved when the refund is created and released if the bank refuses, so money in flight can never be refunded twice.

**Why Redis is a cache, not the lock.** It would be tempting to put the key in Redis with `SET NX` and skip the database. But Redis can lose writes on failover and can be unreachable; if it decided uniqueness, either of those would let a duplicate through or block payments. So Redis only answers retries quickly, every decision that matters is made by SQL Server's unique index, and an outage of Redis makes the API slower, never wrong.

**Why hash the request body.** An idempotency key reused with a different amount is a client bug. Returning the old payment would hide it; creating a new one would break the promise of the key. Storing a SHA-256 of the normalized body lets the API answer `422` instead.

**Trade-offs and what a production system would add.**
- The outbox is polled every second; change data capture (Debezium) or SQL Server's `OUTPUT` into a queue table would cut latency.
- `EnsureCreated` stands in for EF Core migrations.
- The bank call is simulated. A real one must itself be idempotent (send the payment id as the acquirer's idempotency key), or a crash between the bank call and the commit could charge twice.
- `X-Merchant-Id` stands in for real authentication (OAuth client credentials or mTLS).

## Design notes

- The idempotency key is unique **per merchant and per scope** (payment or refund), so two merchants can use the same key.
- A SHA-256 hash of the normalized request body is stored with the key. Same key + different body = client bug → `422`, never a silent overwrite.
- The outbox is polled rather than using CDC to keep the demo dependency-free.
- Delivery is at-least-once; correctness comes from the idempotent consumer, not from the broker.
- **The race:** two identical requests can both pass the "does this key exist?" check. The database unique index lets only one insert win; the loser catches the violation, reloads the winner's row and returns it (`Replayed`), or `422` if the bodies differ. `ConcurrentRequestTests` reproduces this deterministically.
- On a consumer retry the message is republished *before* the original is acknowledged, so a crash can cause a duplicate but never a loss; the idempotent handler absorbs the duplicate.
