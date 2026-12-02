# Store Order Intake Service

A local .NET 10 / C# implementation of the Senior .NET Engineer assessment. The service replays OMS messages, makes an authoritative accept/reject decision, reserves store/date capacity, and emits decisions through an in-memory channel. No Azure subscription is needed.

## Run locally

Prerequisites: .NET 10 SDK (`dotnet --version` should report 10.x), Git, and OS time-zone data (IANA zones; on Windows use the default ICU-enabled .NET globalization support). From the repository root:

```bash
dotnet build StoreIntake.slnx
dotnet run --project src/StoreIntake -- --urls http://localhost:5080
```

Wait until `GET /replay` reports `completed`. The default input files are copied to the build output; they can be replaced using `--Intake:CapacityConfig=/path/config.json` and `--Intake:Messages=/path/messages.json` after the `--` separator. The default worker replays messages in file arrival order, not timestamp order. To exercise the concurrent consumer with the same data, pass `--Intake:ParallelReplay=true`; competing orders can win in different orders in that mode. Restarting starts with empty in-memory state and replays the input again.

```bash
curl http://localhost:5080/replay
curl http://localhost:5080/stores/101/capacity/2026-11-23
curl http://localhost:5080/stores/245/capacity/2026-11-24
curl http://localhost:5080/decisions
```

The capacity API returns `resolved.limits` (`maxOrders`, `maxItems`), source (`base`, `override`, `shut-off`), reason and effective base date, committed and remaining (`orders`, `items`), plus availability and cutoff/staging deadlines for each assigned carrier in local time with offset and in UTC. Unknown store: HTTP 404; invalid date: HTTP 400. The optional diagnostic endpoints expose replay status and the in-memory decision stream. The decision worker also logs each published event.

### Run tests

```bash
dotnet run --project tests/StoreIntake.Tests
```

This is a dependency-free executable regression suite (not an xUnit/VSTest project). It exits nonzero if any test fails. It covers precedence, exact cutoff and DST, duplicate/stale versions, same-date updates, cross-store moves, rejection retention, all simultaneous reason codes, concurrent capacity contention, concurrent duplicates, invalid messages, and fixture replay. Optional independent fixture oracle: `python3 ai/verify-fixtures.py` (Python 3.9+ and IANA time-zone data).

**Verification status:** the Python fixture oracle was executed successfully and all 16 expected outcomes matched. The .NET SDK is not available in the authoring environment and network access prevented downloading it; C# compilation, test execution and HTTP smoke tests have not been performed. Run the commands above before submission. The optional Blazor UI is deliberately omitted.

## Expected outcome of every input message

Results below use the default arrival-order replay. Reason codes list every failing business dimension. Duplicate/stale/invalid deliveries do not create new decision events.

| Arrival | Message | Order / version | Outcome | Reasons / explanation |
|---:|---|---|---|---|
| 1 | m-001 | O-1001 / 1 | Accepted | 4 items; first reservation |
| 2 | m-001 | O-1001 / 1 | Duplicate | Same message ID; original decision retained |
| 3 | m-003 | O-1003 / 2 | Accepted | Full snapshot; reserve 5 items |
| 4 | m-004 | O-1003 / 1 | Stale | Version 1 is older than version 2 |
| 5 | m-005 | O-1004 / 1 | Accepted | 1 item; reaches 3 orders / 10 items |
| 6 | m-006 | O-1005 / 1 | Rejected | `NO_ORDER_CAPACITY` |
| 7 | m-007 | O-1006 / 1 | Rejected | `PAST_CUTOFF` (16:30Z > 16:00Z in Detroit) |
| 8 | m-008 | O-2001 / 1 | Rejected | `NO_ORDER_CAPACITY`, `NO_ITEM_CAPACITY`, `STORE_SHUT_OFF` |
| 9 | m-009 | O-2002 / 1 | Accepted | Chicago cutoff is 17:00Z; sent at 16:30Z |
| 10 | m-010 | O-1007 / 1 | Rejected | `CARRIER_UNAVAILABLE` (PARCEL blackout) |
| 11 | m-011 | O-0901 / 1 | Rejected | `PAST_CUTOFF` (Detroit EDT: 15:00Z) |
| 12 | m-012 | O-0902 / 1 | Accepted | Detroit EST cutoff: 16:00Z |
| 13 | m-013 | O-2003 / 1 | Rejected | `NO_ITEM_CAPACITY` (new schedule: 10 items, requested 12) |
| 14 | m-014 | O-1008 / 1 | Accepted | Black Friday override permits 15 items |
| 15 | m-015 | O-9999 / 1 | Invalid / quarantined | Unknown store and zero quantity; no business decision |
| 16 | m-016 | O-1009 / 1 | Rejected | `NO_ORDER_CAPACITY`, `NO_ITEM_CAPACITY` (shared with PARCEL) |

Totals: 16 deliveries; 6 accepted, 7 rejected, 1 duplicate, 1 stale, 1 invalid. 13 decision events. Store 101 on November 23 has remaining capacity of 0 orders and 2 items. PARCEL cutoff/staging: 11:00/11:30 local (16:00/16:30 UTC); LASTMILE: 14:00/15:30 local (19:00/20:30 UTC).

## Design notes

### Assumptions and product-owner questions

| Assumption implemented | Question for product owner |
|---|---|
| All-or-nothing acceptance. Items are the sum of positive quantities; no partial reservation. | Can OMS split an order or accept some lines? |
| Updates contain a full snapshot. A higher version can arrive before create; equal/lower versions are stale, even after a rejection. Message IDs identify immutable deliveries. | Are updates patches? Is version global per order or per routing attempt? How should same-version conflicting payloads be handled? |
| A successful update replaces its own active reservation atomically, including moves across stores/dates. A rejected update retains the previous accepted reservation. | Does a failed update cancel the prior allocation? How are cancellation and rerouting represented? |
| Late means `sentAt` strictly after cutoff; equality is allowed. No wall-clock arrival check. Known unassigned/blackout carriers still have computable cutoffs; unknown carrier has no cutoff. | Should delayed delivery, clock skew, or an already passed staging deadline affect acceptance? |
| Invalid envelopes/payloads (unknown store, missing values, nonpositive quantity, etc.) go to local quarantine, not a business decision. Unknown carrier with otherwise valid payload is a business rejection. Invalid IDs are not reserved; corrected messages can retry. | Is a distinct validation event required for OMS? What is the DLQ retention/replay policy? |
| No effective base schedule means zero base capacity; overrides and shut-offs still take precedence. All shut-off failures include both capacity codes and any carrier/cutoff failures. | Should missing schedule be an operational error? Should shut-off suppress the other capacity codes? |
| Config is static for each process. For ambiguous local wall times use the earlier UTC instant; nonexistent deadlines fail as bad configuration. | What are the intended policies for DST gaps/overlaps and live capacity changes? |
| File replay preserves arrival order; concurrent callers compete by lock acquisition. | Is strict FIFO across store/date required when multiple orders compete for the final slot? |

### Key decisions and trade-offs

- Separate pure capacity/time-zone resolution from the intake state machine and ASP.NET read endpoints. Use `DateOnly`, `TimeOnly`, `DateTimeOffset`, and `TimeZoneInfo`; subtract buffers in store wall time before converting to an instant. No current-time dependency.
- A single process-wide lock makes deduplication, version check, capacity check, active reservation replacement, decision history, and channel write one critical section. API reads acquire the same lock. This prevents check-then-act races, including cross-store moves, at the cost of serializing unrelated writes. A simple single lock is appropriate for a small local assessment, not a scale-out design.
- In-memory dictionaries retain order snapshots, latest versions, prior decisions, receipts and committed loads. The unbounded channel publishes events after the state mutation within the lock; a separate hosted worker consumes it. No durability across restart, backpressure, replay acknowledgments, or exactly-once external delivery is claimed. A production implementation needs persistent inbox/outbox and bounded retention.
- Keep the provided input unchanged. Use deterministic default replay for auditability and optional parallel replay plus parallel tests for contention. No external packages or cloud resources are required. API authentication, observability infrastructure, dynamic configuration, cancellation workflows and UI are outside this assessment.

### Azure target architecture (written only)

```mermaid
flowchart LR
    OMS[OMS] --> IN[Service Bus intake queue]
    IN --> W[Container Apps worker]
    W --> DB[(Azure SQL: inbox / orders / capacity / outbox)]
    API[Container Apps read API] --> DB
    DB --> OUT[Outbox publisher]
    OUT --> T[Service Bus decision topic]
    T --> OMS
```

| Choice | Why it fits | Alternative rejected |
|---|---|---|
| Messaging: Azure Service Bus queue, peek-lock, DLQ; optional order-ID sessions | At-least-once commands, retries and poison-message handling fit OMS intake; version checks remain mandatory. | Event Hubs: optimized for streaming/offset consumption, less convenient for per-message command settlement. |
| Data: Azure SQL Database | A single transaction can atomically update inbox, order versions, old/new capacity rows and outbox even across store/date keys. | Cosmos DB: cross-partition reservation moves cannot use a single transactional batch. |
| Compute: Azure Container Apps (separate worker and read API) | Run familiar .NET hosted services, scale independently based on queue backlog and API demand. | AKS: cluster operations are unnecessary for this relatively small service. |
| Decision publishing: SQL transactional outbox + Service Bus topic | Commit decisions with reservations, then retry publishing independently using stable event IDs. Multiple OMS consumers can subscribe without coupling intake to downstream availability. | Direct send after DB commit: a crash between the two can lose a decision. |

Production concurrency: use unique indexes for inbox message ID and order ID; lock the order and affected capacity rows in a consistent order (or use serializable transactions with bounded retries); acknowledge the input only after commit. The outbox dispatcher claims batches with leases, marks published only after broker acknowledgment, and tolerates duplicate publication on crash. OMS deduplicates by event ID; do not rely on a finite broker duplicate-detection window for correctness. Persist quarantined messages with retention controls. Use managed identities, private networking, structured logs and Application Insights metrics for backlog age, rejection reasons, retries, outbox lag and capacity invariants. Limit concurrency to protect SQL and alert on DLQ growth.

## AI artifacts

See [`AGENTS.md`](AGENTS.md), [`ai/assessment-context.md`](ai/assessment-context.md), [`ai/usage.md`](ai/usage.md) and [`ai/verify-fixtures.py`](ai/verify-fixtures.py). Git commits record the implementation stages. The AI generated the solution; local C# verification is still required before claiming the code passes.
