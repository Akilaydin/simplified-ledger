# Simplified Ledger

A single EUR ledger for reserving, committing and releasing funds.

ASP.NET Core (.NET 10), PostgreSQL 16, Npgsql and Next.js.

## Run locally

Requires Docker and Docker Compose.

```sh
docker compose up --build -d
```

- Web UI: http://localhost:3000
- API: http://localhost:8080
- Health: http://localhost:8080/health

A fresh ledger starts with €1,000.00. Normal restarts preserve data.

To reset the ledger (**deletes all ledger data**):

```sh
docker compose down -v
docker compose up --build -d
```

## Tests

```sh
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from tests
docker compose -f docker-compose.test.yml down
```

Integration tests use a real HTTP server and an isolated PostgreSQL database. The test command returns the runner's exit code and writes `test-results/ledger-tests.trx`. Preserve the exit code before cleanup when scripting.

For manual recovery verification, create reservations, restart the application with `docker compose down` followed by `docker compose up -d`, and compare balances and history. Repeat with `docker compose kill backend postgres` followed by `docker compose up -d`.

## Design

- Money is stored as integer cents; available balance equals booked minus reserved.
- Financial operations use a single PostgreSQL transaction and a ledger row lock (`SELECT ... FOR UPDATE`, READ COMMITTED). Database constraints and a unique reference protect invariants.
- Repeating a successful operation returns its current result without changing balances. References are case-sensitive URL-safe identifiers (1–128 ASCII letters, digits, or `-_.~`; excluding `.` and `..`).
- PostgreSQL persists data in a named volume; startup initialization never overwrites existing balances.
- Next.js proxies API requests at runtime. The UI validates input, shows operation results and refreshes the ledger. Unconfirmed outcomes require a refresh before retrying.

## Requirements coverage

| BRD | Implementation / verification |
| --- | --- |
| BR-01–04 | LedgerStore, transaction history; Lifecycle_and_history |
| BR-05–07 | Input validation, database constraints, balance and transition checks; validation and rejection tests |
| BR-08–09 | Idempotent replays and row locking; idempotency and concurrency tests |
| BR-10, NFR-01 | Atomic writes, persistent volume; restart and recovery checks |
| NFR-02 | Thousand_records_and_ten_concurrent_requests: 1,000 records, 10 concurrent requests, at least 95% within 5 seconds |
| NFR-03–04 | Validation, sanitized errors and structured JSON logs; rejection and audit tests |
| FR-01–05 | Balance cards, reservation form, history, actions, feedback and refresh; manual browser checks |
| Sections 6–8 | Docker Compose, fixed HTTP API, integration tests and TRX report |

## Scope and trade-offs

- Designed for local evaluation, not public deployment: no authentication, TLS or pagination.
- The single ledger write lock prioritizes correctness over throughput. Separate balance and history reads may briefly reflect different committed snapshots.
- Unsupported legacy references, if present, require manual reconciliation; existing records are never silently rewritten.
