# Run storage boundary

`IWorkflowRunStore` in Hosting is the replaceable **local synchronous** run-persistence boundary and the authoritative run-event sink. Consumers select the store when configuring the workflow host. `LocalWorkflowRuntime`, its sequenced controller and the read-only journal observer must use the same store so writes, derived state, playback, and reconciliation agree. Core's workflow, event, client and observation contracts do not change. Network/distributed storage and asynchronous persistence APIs are not established by this local contract. A second write-only sink is not part of this contract; secondary export/telemetry would need explicit lag and failure behavior.

## Commit contract

| Operation | Guarantee |
| --- | --- |
| `Create(revision, input)` | Publishes one empty queued run with its exact revision, hash and definition; input is bounded to 16,384 characters |
| `Append(runId, expectedSequence, events)` | Atomically publishes 1–256 events and their derived state against the last committed sequence |
| `Get(runId)` | Returns a consistent committed snapshot, or null for an unknown identity |
| `List()` | Returns recorded snapshots without invoking a workflow, model or tool |

A batch must contain consecutive event sequences for the same run and pinned revision. It cannot append to a terminal history or place an event after a terminal outcome within the batch. Validation or an expected-sequence conflict publishes nothing. A stale sequence raises `WorkflowRunStoreConflictException`; it is not an instruction to retry execution. The single-event extension uses the event's sequence minus one as its expectation.

```mermaid
sequenceDiagram
    participant Runtime as Sequenced runtime writer
    participant Store as Host-selected run store
    participant Observer as Read-only observer
    Runtime->>Store: Append expected sequence N and event batch
    Store->>Store: Validate identity, sequence and terminal boundary
    alt Expected sequence matches
        Store->>Store: Commit events and resulting state together
        Store-->>Runtime: Complete committed snapshot
    else Stale writer
        Store-->>Runtime: Conflict with no published changes
    end
    Observer->>Store: Read snapshot or event prefix
    Store-->>Observer: Complete committed evidence
```

State is derived from committed events, including independent pause and approval holds. An experimental protected `approval.requested` request (default off, [approvals](approvals.md#experimental-protected-request-copy)) stays inside the event's `Data` string, so both stores carry it verbatim with no schema change; an older build derives `waiting-approval` from the event kind and cannot show or decide it. `run.outcome-unknown` is a distinct terminal status (`outcome-unknown`), not a live `running` state. SQLite also stores the sequence/status projection in the same transaction and checks it against the event history on reads. Events and persisted state cannot independently advance through this API. The workflow authoring catalog remains a separate store and transaction.

## Select a store in a consumer

The default helper still supplies `FileRunJournal` lazily. To replace it, register an implementation before `AddLocalWorkflowRuntime`:

```csharp
builder.Services.AddSingleton<IWorkflowRunStore>(_ =>
    new SqliteWorkflowRunStore("data/runs.sqlite3"));
builder.Services.AddLocalWorkflowRuntime("data/file-fallback");
builder.Services.AddSingleton<IWorkflowRunObserver>(services =>
    JournalRunObserver.FromStore(
        services.GetRequiredService<IWorkflowRunStore>()));
```

The runtime and observer must use the same store. An explicit store avoids resolving/creating the file fallback. Existing file-journal and runtime constructor signatures remain available. `JournalRunObserver.FromStore` selects a custom store without introducing constructor ambiguity for existing DI registrations. The helper selects the runtime constructor explicitly; custom direct DI registration should do the same when both the legacy file and new store constructor are available. Registration alone enables no observation endpoint, grants no capabilities and creates no authoring catalog.

Studio accepts `WorkflowStudio:RunStore=file|sqlite` (environment `WorkflowStudio__RunStore`), default `file`. SQLite stores runs in `runs.sqlite3` under `WorkflowStudio:DataDirectory`; the authoring catalog stays in `workflows.db`. This data directory belongs to the Studio host and must remain outside any opened/exported project folder. A temporary data directory is suitable only for explicitly disposable runs; it can disappear without notice and is not a retention policy. The standalone sample uses `WorkflowService:RunStore=file|sqlite` and places `runs.sqlite3` inside its journal-directory argument. Direct, queued and optional observation modes use the selected store. Unknown values fail explicitly. Switching stores selects a different history: **there is no automatic file-to-SQLite migration**. Keep the same store/path for ongoing observation and back up old data before switching.

## File implementation and legacy histories

The file store has one writer instance and one runtime owner per directory. In-process `FileRunJournal` instances for the same normalized path share an access gate, so a local reader does not hold a snapshot open while another instance replaces it. The ordinary runtime acquires the built-in store's exclusive local ownership handle before startup interruption; read-only observers do not acquire that ownership handle. The store writes a complete `<run-id>.snapshot.json` to a unique same-directory temporary file, flushes it, then publishes by rename. Readers see the old complete snapshot or the new one. Read-only observers allow delete sharing; overwrite retries briefly on transient Windows file-access denials before returning a persistent error. Temporary files are ignored; they are not evidence of committed work. This rewrites a run's full history on each commit and is intended for small local workloads.

Older Windows builds hashed indented JSON with CRLF while portable hashes use LF. Readers accept either known representation for existing run headers and published revisions, retaining the stored hash so audit identity remains unchanged. New revisions and package imports use the portable LF hash. Unknown or inconsistent hashes remain invalid; the journal never rewrites, drops, or repairs evidence just because a legacy hash is recognized.

Run history verifies the captured definition hash and event identity/sequence without rerunning the current workflow validator against that historical definition. This keeps recorded evidence readable across validator changes; new revisions and new runs still require current validation, and resume paths revalidate before execution.

Legacy `<run-id>.run.json` plus `.events.jsonl` histories remain readable. A successful first append publishes the complete snapshot and leaves the legacy files untouched; subsequent reads prefer the snapshot and listing deduplicates identities. Failed validation does not migrate a run. Truncated/corrupt legacy evidence fails closed rather than being repaired or replayed. Back up journals before upgrading; older binaries do not understand snapshots and must not write an upgraded directory. Old legacy copies become stale after migration and are not a downgrade mechanism.

Atomic rename plus file flushing is not a guarantee against every filesystem/power-loss failure. Only one instance may write the file directory; its process-local lock is not cross-process ownership or a distributed compare-and-swap. Independent read-only observer instances are supported. Do not use network shares or multiple writers as a production deployment strategy.

## SQLite implementation

`SqliteWorkflowRunStore` uses a dedicated database identity and schema version 3 (version 2 adds checkpoint storage; version 3 adds a separate host-attributed reconciliation decision table), independent of the authoring catalog schema. It refuses another application's database or an unsupported version. Parameterized inserts, foreign keys, unique event sequences and immediate write transactions serialize independent connections. Each batch inserts events and updates expected sequence/status before one commit; an error rolls back both. Snapshot reads use a read transaction. Connections disable pooling and request SQLite `synchronous=FULL`. For parameterized workflows, the run header includes effective parameter values alongside the pinned definition and input; values are stored as plain audit data. Folder-source runs additionally persist their captured layout and source provenance (project/workflow IDs and source/manifest/layout/archive hashes). The definition's existing semantic hash remains separate from source and presentation hashes. New readers retain support for records that omit these optional fields. Captured layout and provenance remain in the same authoritative store. Older/custom stores must opt into `IParameterizedWorkflowRunStore` before the runtime will admit parameterized definitions.

Multiple storage clients can detect competing writes; this **does not permit multiple runtime owners**. Built-in stores now provide a local exclusive owner handle honored by runtime hosts. Each ordinary local runtime still interrupts unfinished histories when starting/stopping. Hosts must retain one exclusive runtime owner. See [ownership and opt-in deterministic checkpoint recovery](checkpoint-recovery.md). Backup/restore, migrations, filesystem guarantees, retention, encryption, quotas and operational monitoring remain host responsibilities. Current payloads are plaintext; ordinary database/file records are not tamper-proof.

## Start context header member

An operation start (`StartOperationAsync`, Decision 0080) writes an optional `startContext` member in the run header: `schema` ("1.0"), `interfaceId`, `interfaceRevision`, `implementationRevision`, `operationId`, and optional `requestId` and `actor`. It is written atomically with the header by the gated `IStartContextWorkflowRunStore.Create` overload; there is no event, no sequence shift, no status change, and it enters no hash (the definition content hash and checkpoint evidence hashes are unchanged). Ordinary starts omit the member entirely, so their header bytes are unchanged.

`requestId` and `actor` are host-asserted and unauthenticated; they are never used for authorization, and `requestId` is only a correlation label (no idempotency, dedupe or start-requests table). Both are bounded to 1-128 characters without control characters, and the whole context is validated on create (refused before anything is written) and on read. The member is stored, exported and observed exactly like other header fields (run snapshot and observation JSON, read-only), and Decision 0075's privacy position for persisted identity-bearing free text still applies: hosts should not put secrets or personal data in these labels.

Compatibility is lenient, not fail-closed: both stores read `RunHeader` with `JsonSerializerDefaults.Web`, which ignores unmapped members. An older build therefore ignores `startContext`, and because `FileRunJournal` republishes a complete snapshot on append, an older build that appends to a run drops the member. The current build preserves it across appends (the file journal rewrites the header it read; SQLite never rewrites `header_json`). Both behaviours are pinned by tests through the real reader options.

## Resilient listing of unreadable runs

`IWorkflowRunStore.List()` is all-or-nothing: one unreadable run (for example a run written by a newer build whose header carries a member this build does not map, so the content-hash check fails with `Run header identity/content mismatch.`) makes it throw for the whole store, while `Get` of the other runs still works. Reads stay fail-closed; `MatchesHash` and validation are unchanged, and `Get` of the unreadable run still throws.

The optional `IReadableWorkflowRunStore.ListReadable()` (implemented by `FileRunJournal` and `SqliteWorkflowRunStore`; the `ListReadable` extension wraps `List()` for stores without it) returns `Runs` plus `Skipped` entries (`RunRef`, short fixed `Reason`: `content hash mismatch: the run was written in a newer format` or `unreadable`; no raw payload). Only per-run read failures (invalid data, JSON, I/O) are skipped; other errors still propagate. Display consumers use it through the optional Core capabilities `IWorkflowRunListingClient` (`LocalWorkflowRuntime`, `PublishedWorkflowClient`) and `IWorkflowRunListingObserver` (`JournalRunObserver`, `HttpWorkflowRunObserver`, HTTP route `GET <prefix>/runs/readable`). Studio's run history and the observation panel show "N runs could not be read by this build (they may have been written by a newer version)." The notice carries no run identifiers. `MarkUnfinishedAsInterrupted` (runtime start and stop) uses the same readable listing: it interrupts readable non-terminal runs and leaves unreadable runs untouched, never appending to a run it cannot interpret. It returns the skipped count, and `LocalWorkflowRuntime` logs one warning with that count (no run identifiers) instead of failing to start or stop; append and other non-read errors still propagate. A run left untouched stays non-terminal, so a build that can read it will interrupt it on its own next start.

The JSON list routes keep their plain-array bodies so existing clients are unaffected, but now return readable runs only and add the skipped count in an `X-Skipped-Runs` response header: Studio's `/api/runs`, the project-scoped `/api/projects/{projectId}/runs` summaries and the legacy `<prefix>/runs` observation route. The header is sent whenever the backing client/observer supports resilient listing (`LocalWorkflowRuntime`, `PublishedWorkflowClient`, `JournalRunObserver`); a custom client or observer without that capability keeps the strict all-or-nothing list and sends no header. `GET <prefix>/runs/readable` remains the route that names skipped entries. `HttpWorkflowRunObserver.ListRunsAsync` is unchanged and ignores the header. The in-process `ListRunsAsync`, `List()`, `Get` and `MatchesHash` stay strict.

## Failures, restart and future recovery

A storage commit is not atomic with an external model/MCP call. A connection, filesystem or commit-acknowledgement failure can leave the caller uncertain; inspect persisted evidence and reconcile rather than blindly retrying an external action. A failed event write may also prevent recording the failure itself. The store does not claim exactly-once effects or continuous availability.

Graceful stop cancels process-owned continuations. Restart appends interruption evidence to unfinished runs without calling tools/models; approvals and pauses do not regain executable continuations. The separate [checkpoint host](checkpoint-recovery.md) now supports explicit deterministic saved-suspension recovery using native framework state. Ordinary runtime registration still adds no recovery. Distributed leases, arbitrary-crash/worker failover, transactional dispatch/outbox, crash-resumable approvals and external-call recovery require separate milestones and failure proofs. See [run control](run-control.md), [approvals](approvals.md) and the [roadmap](roadmap.md).

## Verification

`RunStoreTests` runs shared file/SQLite checks for immutable evidence after reopen, complete batches, invalid-batch rollback, terminal protection, stale-writer conflicts, competing writers, concurrent read-only prefixes, host-selected runtime/observer consistency and restart interruption. SQLite fault injection aborts the state update **after event insertion** and verifies both records/state roll back. Tests reject corrupt state, future schema versions and unrelated databases. Legacy fixture checks cover copy-on-write migration and ignored temporary files.

`python3 scripts/service_smoke.py --dotnet /path/to/dotnet` exercises direct/queued pure and real MCP workflows against both stores. Studio browser suites can run with `WorkflowStudio__RunStore=sqlite`; consumer-observation smoke can run with `WorkflowService__RunStore=sqlite`. These checks exercise local persistence and read-only playback, not recovery of unfinished workflow execution. CI runs .NET tests on Windows/Linux and browser/Python integration checks on Linux. The integration job uses SQLite for the Studio suites and consumer observation; the provider protocol fixture retains the default file-backed path.


## Optional reconciliation reads

SQLite's `IWorkflowRunReconciliationStore` reads snapshot and checkpoint metadata under one read transaction. `JournalRunObserver` exposes the optional Core observer capability and falls back to snapshot-only work assessment for file/custom stores without it. `IWorkflowRunReconciliationDecisionStore` keeps human assertion metadata in a separate table and validates its cursor and exact unresolved target under an immediate write transaction; it never appends to execution history. This is an optional trusted-host API with no mapped HTTP route; the host must authenticate the actor provider and authorize all reads and writes. File/custom stores remain read-only for reconciliation assertions. See [run reconciliation](run-reconciliation.md).

## Captured presentation for direct authoring runs

The catalog-backed `PublishedWorkflowClient` can start a definition directly without publishing it. When the catalog also implements `IWorkflowDesignCatalog` and its saved definition has the same canonical draft serialization as the supplied executable definition, all four direct start variants capture that saved layout in the run header. A different definition with the same workflow ID does not borrow the saved layout. Later authoring changes cannot alter the captured node labels, comments, positions, or routes.

A presentation-only header does not assert folder source provenance. Both built-in stores validate its layout structure and 1 MiB serialization bound before persistence and on read. Source-provenance headers keep their existing required layout and source/hash checks. New readers still accept existing records without layouts; older readers that require provenance whenever a layout is present cannot read new presentation-only records. This is not a downgrade-compatible storage change. Published starts retain their existing revision-layout lookup behavior.
