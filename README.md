# Simplified Ledger

A single EUR ledger with durable reservations, commits and unwinds. Implementation of the Simplified Ledger interview exercise (BRD v1.7).

## Run locally

Requires Docker and Docker Compose. From the repository root:

```sh
docker compose up --build -d
docker compose ps
```

- Web UI: http://localhost:3000
- API: http://localhost:8080
- Health: http://localhost:8080/health

The initial balance is €1,000.00. `docker compose down` stops and removes the containers but retains the named PostgreSQL volume.

For a **clean evaluation installation**, explicitly delete the ledger volume (this deletes all existing ledger data):

```sh
docker compose down -v
docker compose up --build -d
```

## Tests

Run the xUnit integration tests with an isolated PostgreSQL 16 instance and a real Kestrel HTTP server:

```sh
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from tests
docker compose -f docker-compose.test.yml down
```

The test command returns the test runner's exit code. The machine-readable report is written to `test-results/ledger-tests.trx`; the console and TRX include the measured request durations for NFR-02. Preserve the exit code before cleanup when scripting this command. The test database uses tmpfs and has no access to the application ledger volume.

To verify persistence manually, create an active reservation and a committed transaction in the UI, note the balances and history, run `docker compose down` and `docker compose up -d`, then compare the state. Repeat after `docker compose kill backend postgres` and `docker compose up -d`. Finally, a clean reset with `down -v` must restore the initial balance and empty history. These reset/restart checks affect only this Compose project.

## Design

- ASP.NET Core (.NET 10), Npgsql and PostgreSQL 16; Next.js App Router with TypeScript. No ORM or external services.
- References are case-sensitive, unchanged strings of 1–128 ASCII letters/digits or unreserved URL characters (`-`, `_`, `.`, `~`); the exact values `.` and `..` are excluded. The API rejects unsupported references with HTTP 400 before reserving funds, so every accepted key is addressable as one path segment.
- Amounts are integer EUR cents (`BIGINT` in the database, `long` in C#). Available funds are computed as booked minus reserved. The frontend converts decimal text to integer cents using BigInt, not floating-point multiplication.
- Each mutation acquires the single ledger row using `SELECT ... FOR UPDATE` at READ COMMITTED, before reading the reference. All writers take locks in the same order. This serializes mutations across API instances; the reference primary key and database checks provide additional protection. Changes to balances and the transaction row are committed atomically, before a success response is sent.
- Replays return the original transaction in its current state, without changing its amounts or timestamps. Rejected operations dispose the uncommitted transaction, leaving both balances and history unchanged.
- PostgreSQL uses its normal durability settings. Schema and seed initialization run in an advisory-locked transaction; existing balances are never overwritten by startup. The database lives in the named volume.
- A runtime Next.js route handler proxies the same-origin `/api/*` requests to the backend. The UI refreshes both balance and history after operations; it displays errors and warns if refresh fails.
- Errors use JSON with a public message and code. Container stdout contains JSON logs with operation, reference, amount (where available), outcome, rejection reason, status and trace identifier.

## Requirements and verification

| Requirement | Implementation / verification |
| --- | --- |
| BR-01, BR-02, BR-03 | LedgerStore create/transition; Lifecycle_and_history |
| BR-04 | Suspenses table and ordered list; Lifecycle_and_history |
| BR-05 | Strict JSON and reference validation, unique reference PK, amount constraint; Invalid_creation_does_not_change_state, Unsupported_references_are_rejected_before_reservation, Reference_length_boundary_and_exact_round_trip |
| BR-06 | Locked available balance check, database constraints; Rejections_have_no_financial_effect, Competing_creations |
| BR-07 | Only active-to-final transitions; Rejections_have_no_financial_effect, Commit_and_unwind_cannot_both_win |
| BR-08 | Same-reference/same-amount and final-state replays; Idempotency_including_final_states_and_rejected_creation |
| BR-09 | Single ledger row lock; Competing_creations, Commit_and_unwind_cannot_both_win |
| BR-10 | Durable SQL transaction, named volume, idempotent seed; rejection tests and restart procedure above |
| NFR-01 | PostgreSQL recovery and atomic writes; kill/restart procedure above |
| NFR-02 | Thousand_records_and_ten_concurrent_requests (10 concurrent requests including full history, at least 95% within 5 seconds) |
| NFR-03 | Strict parsing, sanitized error responses and invariant checks; validation/rejection tests |
| NFR-04 | Structured JSON console logs; Financial_operations_are_audited_in_json_logs |
| FR-01, FR-02 | Balance cards and reservation form in frontend/app/page.tsx |
| FR-03, FR-04 | Transaction history rows and per-row Commit/Unwind actions |
| FR-05 | Errors, post-operation refresh and initial load; UI verification through port 3000 |
| Sections 6–8 | Compose runtime/test configurations, fixed API routes in Program.cs, TRX report and this README |

## Limitations

This is deliberately a local, single-ledger application. The global write lock limits throughput, but simplifies correctness within the specified load. There is no authentication, TLS, pagination or production deployment configuration. Do not expose it to untrusted networks. Existing volumes are never rewritten or reset by the reference validation change. Any active legacy reference outside the supported alphabet/length is retained but cannot be transitioned via the API or UI; it requires explicit operator reconciliation before further use. No automatic key renaming or balance changes are performed. The UI fetches balance and history separately; under another client's concurrent writes, the two reads can temporarily represent different committed snapshots. Refreshing shows current data. An ambiguous connection failure after a commit is resolved by replaying the same reference and action.
