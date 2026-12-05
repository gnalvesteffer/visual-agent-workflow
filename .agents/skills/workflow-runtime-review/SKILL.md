---
name: workflow-runtime-review
description: Use when changing Agent Framework translation, execution semantics, parallelism, loops, retries, cancellation, approvals, checkpoints, or durable recovery.
---

# Workflow runtime review

Read [project-guide](../project-guide/SKILL.md). Use [microsoft-agent-framework](../microsoft-agent-framework/SKILL.md) to verify version-specific framework behavior before reviewing execution semantics and recovery here.

## Define semantics before implementing

For each operation specify input/output types, data versus control connections, ordering, join policy, loop bounds, error handling, retries, cancellation, and output completion. Identify how it maps to Agent Framework executors/workflows. A successful no-result exit is distinct from an empty output, failure, or cancellation: preserve its terminal status, caller outcome, and playback semantics. If the framework requires one output executor, keep any adapter-only handoff out of the serialized graph and visible transfer evidence. Avoid a second implicit scheduler with conflicting semantics.

Runs bind to immutable revisions and dependency identities. Definition edits and activation must not mutate active runs. Browser connection lifetimes cannot own execution or approvals.

## Exercise relevant failure boundaries

- UI disconnect/reconnect while execution continues.
- Worker failure before and after state/checkpoint persistence; verify ownership prevents concurrent recovery of the same work.
- External action completes but its response/checkpoint is lost. Mark uncertain outcomes and reconcile rather than blindly retry.
- Duplicate delivery and retry attempts; preserve invocation identity and side-effect policy.
- Parallel completion, join failure, bounded loops, cancellation, and backpressure.
- Approval persists across process restart and resumes only the matching request once under policy.

Use deterministic executors, a controlled MCP fixture, and explicit synchronization/fault injection instead of timing-dependent sleeps. Select cases relevant to the change. Verify durable storage and restart behavior with integration tests; in-memory mocks alone cannot establish recovery.

In unified schema 2.0, a static parallel branch may contain a direct MCP node. Branch topology does not grant access: each tool call still passes through its node-scoped broker policy and retains its invocation/audit identity. Denial, failure, or cancellation must suppress the aggregate join result; a completed sibling side effect cannot be rolled back. Keep historical schema admission unchanged and do not infer branch-local approval support from direct-tool support.

`InProcessExecution.Concurrent` advances connected branch work in Agent Framework supersteps. A longer branch's next node can remain queued while another executor from the current superstep is still running. In deterministic tests, release or settle the sibling before awaiting downstream activation; otherwise the test can deadlock while appearing to show a missing edge. The private production-body Break proof now covers Agent-to-Agent, two direct-MCP nodes, and mixed Agent/MCP branch continuations through this boundary, including persisted success and MCP failure, unknown-outcome, and cancellation evidence in file and SQLite stores. The MCP boundary uses a controlled broker; it does not qualify a real MCP server, and no public iterator contract is implied.

For a Join guarantee that covers duplicates already admitted before commit, account for every delivery with a bounded work identity. Reserve successor work before settling the current delivery, carry ancestor branch counts through nested Fork fan-out, and restore only the parent lineage when a child Join collapses. Hold Join inputs until all admitted work in that activation has settled, then validate the whole batch before emitting a joined result. `OnMessageDeliveryFinishedAsync` closes one receiver's current superstep batch, not an activation-wide descendant drain. Unified schema 2.0 now defers Join commit until this callback, preventing an already-delivered duplicate in the same batch from racing the final unique arrival. This does not account for active descendants that have not yet dispatched a message to the Join. The current `StructuredProofDispatchLedger` exercises broader admission/settlement only in the private structured proof scheduler; it does not change public execution or establish crash/checkpoint recovery or real-server MCP behavior. Its bounded nested-call proof covers one pinned `WorkflowCall` or root `WorkflowInterfaceCall` child in the same root ledger, including a child Fork/Join; it does not establish general nested-call behavior or interface calls inside static parallel branches. File/SQLite tests cover `WorkflowCall` child success, failure, and cancellation playback; the root `WorkflowInterfaceCall` proof covers unique success and an admitted duplicate that suppresses child Join completion and parent Output. A controlled direct-MCP proof confirms node-grant denial suppresses Join completion and workflow completion; this is narrow adapter evidence, not a real service or the complete MCP authority/evidence boundary. The private proof scheduler accounts for one- and two-phase collaboration rendezvous, failure suppression, host cancellation, and timeout. File/SQLite tests persist, reopen, and render successful one- and two-phase collaboration playback; failed/cancelled collaboration persistence and playback remain unqualified. Targeted File/SQLite tests also persist and render scheduler unique-success and duplicate-failure playback. Its Sequence proof covers output admission/settlement, successful aggregation, and a failing output cancelling its sibling, but does not qualify host cancellation or broader Sequence semantics. See [Decision 0076](../../../docs/decisions/0076-nested-fork-join-composition.md).

In the proof-only dispatcher, require an active admitted ticket at the start of
every node dispatch and claim it once. Remove per-ticket claim state when the
delivery settles so memory remains bounded by active work. Do not compare total
admissions to node dispatches: Sequence reserves barrier tickets that can settle
without dispatching a node. This admission audit proves only the private
scheduler path; it does not prove that Agent Framework automatic edge routing
has been intercepted in public execution.

When extending the private dispatch proof across a pinned `WorkflowCall`, keep
the parent delivery active while admitting the child root into the same
root-owned ledger. A separate child ledger would reset the outstanding-work
bound and would not prove whole-run admission accounting. Route child events
through the root sequencer and namespace their scope once. Bound call depth
explicitly for each proof increment; do not infer `WorkflowInterfaceCall`,
approval/MCP, parent-fork composition, recursive calls, or durable playback
from a child Fork/Join success case. Public workflow-call execution remains a
separate boundary from this private scheduler proof.

Do not promise universal exactly-once external effects. Separate browser independence from crash recovery and checkpoint recovery from historical playback. Apply [audit-playback-review](../audit-playback-review/SKILL.md) when changing event instrumentation.

## Latent Wait (Decision 0081, 2026-12-05, increment 3)

`WaitConfiguration.Mode = "latent"` runs on the production Sequence route only, on a host whose gate implements `IWorkflowLatentWaitGate` (otherwise `wait.mode.unsupported` before any event). Derive behaviour from the explicit member and `WorkflowWaitPlacement.LatentWaitVerdicts`, never from topology or the host; a new optional member must be `WhenWritingNull`, tested against an unchanged serial hash, with a reader marker that includes the parent member (`**.wait.mode`). Rules the build rests on (c1, halt then send): timers only signal; the run loop reads a quiescent halt and only then claims each due wait once (record `wait.elapsed` at the claim) and sends under one async lock behind a liveness check; stop, cancel and dispose claim first and never send; registration does not touch the in-flight count (Sequence outputs share one lane count, so a mid-superstep decrement would release the slot or acknowledge a pause while a sibling runs), the halt is the single rebalance point; a mid-run halt never selects output; still-parked waits settle `wait.cancelled` before the terminal; a response nothing consumed faults the run. A pause that holds a sibling at a boundary also holds the claim. Never claim Delay parity. Signal after the token is cancelled (a host `Cancel` cancels its token before it wakes the latent loop), and a stopping halt is a cancel outcome, never a failure: map it to the Cancelled terminal through its own outcome rather than relying on the token being cancelled, while an owner dispose stays an interrupted Failed run. An idle halt with a parked wait is a named fault. The runner's refusal is exactly `WorkflowLatentWaits.CanRun` (fail closed on an unverifiable child). Failing-first and mutation evidence lives in `LatentWait*Tests`; run mutations one at a time and `touch` the restored file, or MSBuild keeps the stale mutated assembly.

## Verified local pause boundary

The current runtime parks the same in-process Agent Framework continuation at awaited node boundaries and before completion. Paused contexts release the shared execution permit but still count against the 32-context admission budget. Test current-node completion, no next-node admission, cancellation while parked, and other work progressing; do not describe this as durable checkpoint recovery. Restart interrupts unfinished owners. See [run control](../../../docs/run-control.md).

On .NET 10, a Generic Host can stop immediately after admission before `BackgroundService.ExecuteAsync` starts. Its loop `finally` may never run. Preserve the immediate-stop regression and finalize pending ownership after the background task completes (or never existed), including when the loop did not start. A stop deadline expiring while a worker remains active does not authorize marking its journal terminal underneath its event writer.

Conditional graphs carry one string value along one selected route. Every output connects once, branch nodes select one true/false port, and exclusive merges accept the selected incoming value without waiting for other arms. Schema-1.18 `core.terminate` nodes are successful string-path exits with no output pin; record `run.terminated` without a result and preserve the termination node identity for playback. Test the chosen terminating arm, the alternate returning arm, terminal storage, and no phantom visible transfer to the framework's internal output sink. Preserve reachability validation and real chosen/unchosen/cancellation/merge-edge tests. For bounded loops, ignore only the one structurally validated body-return edge during cycle checks; bound the body, preserve iteration state in the private message, check cancellation at every node boundary, and distinguish edge delivery by both source node and source pin. Verify predicate exit, cap exit, audit events and playback against the real framework runner. Do not turn an exclusive merge into a parallel barrier or use topological display order as runtime sequencing.

Collaboration journal evidence format follows the region contract (single rendezvous versus a second rendezvous), not the workflow schema label. Repeated region activations in one root run must be grouped by `regionInvocationId` and validated independently. Only the final activation inherits the root terminal outcome; earlier activations may have completed successfully before a later invocation or node fails. Preserve future-payload-version handling, and cover unified-schema runs through both file and SQLite stores.

The implemented approval gate is process-owned: journaled request/decision evidence does not restore a continuation after restart. Test reserved tool invocation IDs, exact action hashes, idempotent/conflicting decisions, cancellation/owner loss and independent manual pause. Never auto-approve on resume or retry an approved external effect on restart. The experimental default-off `ProtectApprovalPayloads` path keeps the input in `ControlledRun` memory only while a request is pending (clear it in the wait's `finally`, and in `Dispose`), gives protected requests a separate v2 action hash that never includes the salt (legacy `ComputeHash` bytes must not change), and fails closed on any tampered commitment, length or version; test it against the parent build's real readers, not only simulations. See [approvals](../../../docs/approvals.md#experimental-protected-request-copy). Approval waits release the active execution permit and retain the bounded admission slot.

Typed array iteration remains a planned capability. Its runtime proof must carry
immutable nested activation frames and scope runtime data values, variables,
parallel join arrivals, and failure attribution to the correct activation.
Nested `Break` targets the nearest iterator; cancellation must settle active
descendants before another item is admitted. A contract fixture that tests
these state keys is not production scheduler or adapter evidence. Keep the
existing predicate-based string Loop separate, and do not admit checkpoint
recovery until frame capture/restoration is proven. See [Decision 0070](../../../docs/decisions/0070-bounded-array-iteration-contract.md).

Any runtime that creates a Sequence coordinator outside the production
Sequence route (the internal body-local barrier seam creates one per pass) must
wire route executors' `recordSequenceTerminal` and register the run's
abandon-unsettled and abandon-after-grace hooks for every live coordinator.
Without them a failed, cancelled or abandoned pass leaves its invocation with
no terminal lifecycle event, and a token-ignoring route hangs host cancel
(verified by `ForEachBodyLocalSequenceHardeningTests`, seam only).
Record such a seam's evidence on definition nodes in the pass scope: a
route's settlement is its invocation's `sequence.output.*` on the Sequence
node, never a `sequence-collector` pseudo-node event in `<pass>/sequence/<output>`
(Studio attribution does not read that scope as a pass), and the joined return is
one connection-less `execution.activated` on the iterator naming the Sequence
invocation, not an activation of the first return connection (verified by
`ForEachBodyLocalSequenceEvidenceShapeTests`, seam only).

When a fork sibling reports an unknown external outcome after a Break cancels
it, preserve the correlated uncertainty and fail the activation run; do not let
the Break turn an unresolved MCP side effect into successful iteration
completion. Verify this settlement through both file and SQLite stores, and
keep the join and later-item admission suppressed.

In the production Agent Framework body path, do not implement iterator Break
by cancelling the whole `StreamingRun`: that conflates activation-local control
flow with host cancellation and may interrupt already-dispatched external
work. Use an activation-local stop-admission signal, drain admitted branch work,
and let a sibling failure or unknown MCP outcome override Break. Until the
framework path proves settlement, restrict the proof topology explicitly;
private scheduler or fixture evidence does not establish production adapter
behavior.

Nested approvals use the root run/revision identity plus an ordered path of call-node IDs and exact child revision/content hashes; the executing child identity, immediate approval-to-MCP edge, input/contract and reserved invocation are bound too. The request/decision events share that path's slash-separated `ScopeId`. Before accepting a decision, validate the path against the definitions embedded in the root snapshot and verify the event scope matches. This identity check does not grant MCP access: host policy still authorizes the child node at dispatch. The current controller supports one pending approval per run, so reject parallel graphs whose two branches can both suspend for nested approval. Keep direct root approval hashes/wire data backward-compatible and test old root requests alongside nested path tampering and playback.

Runtime/controller storage now uses `IWorkflowRunStore`. Validate event/state batches atomically with the expected last sequence. A persistence conflict is not permission to retry external work. SQLite serializes storage writes but provides no runtime lease: startup interruption still requires one exclusive owner. See [run storage](../../../docs/run-storage.md).

Built-in local stores now expose `ILocalRuntimeOwnershipStore`; acquire before startup interruption and retain until all writers stop. Cleanup must run once: an old host's repeated Stop/Dispose must not interrupt a new owner. Saved deterministic suspension recovery is opt-in via `CheckpointWorkflowHost`, not a change to ordinary pause/startup. Reject advanced evidence, stale checkpoint IDs and agent/MCP/approval graphs; never infer generic crash recovery from the native round-trip proof.

Recovery admission now rejects unsettled or ambiguously correlated evidence. A terminal run status does not settle external outcomes; post-authorization tool failures remain unknown without corresponding completion. A read-only reconciliation report neither acquires a lease nor authorizes replay. Preserve the public stale-approval conflict type across cancellation/terminal-cleanup races rather than leaking `WorkflowRunControlException` from an approval decision.


Unified schema 2.0 admits statically nested predicate Loops. Each Loop resolves its own iteration from its activation frame; inner completion restores the parent frame. A root run shares one 1,024 body-pass budget and one 65,536 Loop-scoped evidence budget across nested Loops and pinned WorkflowCall descendants. Child event scopes are prefixed before root accounting, and the shared evidence budget must count each persisted event once. Do not infer Loop/Fork composition from either feature alone: one Loop may contain a complete static Fork/Join region as a body step, but multiple Loops combined with Fork/Join remain rejected until that combined topology is separately reviewed and proven. Keep historical schema execution unchanged. See [Decision 0078](../../../docs/decisions/0078-nested-bounded-loops.md).

## Wait node and host-timed waits

Verified by `WaitExecutionTests` (Decision 0081, first slice). A host-timed wait follows the approval-wait pattern: record `wait.requested` under the gate lock with the timer already created, release the execution slot (keep the admission context), await `Task.Delay(duration, TimeProvider, token)`, record exactly one of `wait.elapsed`, `wait.cancelled` or `wait.interrupted`, then reacquire the slot before the node completes. Decide races by the timer task's state, not by thread timing: Advance-then-cancel is elapsed, cancel-then-Advance is cancelled; a cancel after elapse may or may not throw at the reacquire boundary, so assert only the journal. Distinguish a user stop (`ControlledRun.Cancel`) from a clean host shutdown (token cancelled without a cancel request). Test with a fake clock, never real delays; poll the journal only to observe a background run. Pause is acknowledged at once and does not stop the clock. Reacquire without re-evaluating breakpoints, or a breakpoint hits twice. Keep the capability an optional gate interface (`IWorkflowWaitGate`) so existing gates stay compatible, and make the runner refuse a Wait workflow before any event when the capability is absent. Over-bound durations are rejected at admission, never clamped, and the host re-derives the duration from the captured definition. A wait is never checkpoint-recoverable.


A Wait in a pinned child (Decision 0081, "Sub-workflow Wait", verified by `SubWorkflowWaitExecutionTests`): the host must find the node through the request's call path (`WorkflowWaitClosure.TryResolveCallPath`, exact revision and hash), never by node ID in the root. A child runner must prefix its evidence scope exactly as the parent's recorder prefixes the child's own events, because wait events are written by the gate and bypass that recorder. Any placement rule that bounds concurrency for a Wait must also cover a call node that reaches a Wait, or the single wait slot is bypassed through the call. Closure, cap accounting, and the region rule share one child resolver so they cannot drift.

A Wait on a root Sequence output (Decision 0081, "Sequence output Wait: implementation", verified by `SequenceOutputWaitFactsTests`): `WorkflowWaitPlacement.SequencesWithWaitingOutputs` is the only source for the runner's one-at-a-time dispatch, the placement lift, the validator note and the Studio label; narrow it there, never in a caller. The root one-at-a-time session must stay frame-less (a frame changes boundary scopes and the Wait's null `ScopeId`) and must pass the `sequence:<outputId>` boundary for each later output. Tests that need a sibling to run during a Wait no longer can: stop an earlier output's tool instead and check that the later output's Wait is not requested yet.

## Extracting a Sequence into a pinned child (Core planner)

Verified by `WorkflowChildExtractionTests` (Core) and `ForEachExtractedChildEquivalenceTests` (AgentFramework); Decision 0070, "Extract selection to child workflow: review outcome". `WorkflowChildExtraction.Prepare(source, layout, selection, childId)` is pure (no I/O, publish or state) and the source may be an otherwise-invalid inline Sequence-in-For-Each graph, so it never relies on `Validate(source)`. It returns diagnostics instead of throwing for domain refusals (only a malformed layout throws) and, when extractable, a schema 2.0 `ChildDraft` that already validates, its layout, a boundary plan and the expected content hash. `Bind(PublishedWorkflowRevision)` takes the revision the caller published from that draft and returns the parent with a pinned `WorkflowCall`, the entry and the single `feedback` return rewired, and the region removed; it refuses (`extract.bind.hash`, `extract.bind.boundary`, `extract.bind.parent-invalid`) rather than returning an invalid parent.

Rules to keep when extending it:
- Parameter mappings on `WorkflowCallConfiguration` map parent workflow parameters to child parameters, not per-item data wires. A per-item value reaches the child only through the call's single `in` pin, so a region may read one outside value (`extract.crossing.multiple` otherwise) and return one data value (`extract.exit.multiple`), each string or json (`extract.crossing.type`); shaped json is refused (`extract.json.shaped`). Parameters the region's nodes reference are copied into the child and mapped to the same parent id.
- The region is derived from the graph (everything reachable from the Sequence's outputs up to the For Each `feedback` pin), then compared with the selection; reconvergent routes, a route that leaves, a second entry, or a Sequence outside a For Each body are refused. Sequence path validation caps a route at 16 nodes, so the 256-node guard fires first only on shapes `Validate` would also reject.
- Keep the refusal list near a dozen codes. If a new case needs more, hold the action and review instead of adding codes.
- The preview diagnostic (`extract.preview.budget`) must keep saying that the call still spends one body pass per item from the shared 1,024 pool and that evidence moves to `<for-each>/N/<call node id>`. Do not claim extra per-item passes: the equivalence test pins three passes for three items.
- There is no Studio action. Studio waits for friction evidence and a separate atomicity and undo review (orphan child draft, parent-only undo).

**Timing in tests (2026-12-03).** A test that advances a `ManualTimeProvider` past a deadline can race timers other threads register during the `Advance` (for example the 5 s abandon grace): advance exactly to the deadline, and replace fixed `Task.Delay` negative-assertion windows with a deterministic pending-state read. The MCP broker's invocation deadline includes stdio process start, so a test with a short deadline must connect the client first and hand it to the registration. Reproduce suspected flakes under bounded CPU burners before declaring them flaky or fixing them.

Latent routing is fail-closed and decided once (Decision 0081 increment 2b). Use `WorkflowLatentWaits.MayContain` (a latent Wait OR any uninspectable child in the closure), never `Contains`, to choose the segmented loop or to admit a run; `Contains` stays the precise "proven latent" query. `WorkflowRunner.LatentWaitScan` evaluates a root run once, before `RunStreamingAsync` registers anything, and is shared with child runners (a clear parent seeds its pinned children) and For Each bodies; do not call `WorkflowWaitClosure.Analyze` per child or iteration. `ForceSegmentedRunLoop` and `SegmentedRunLoopEntries` are `[Obsolete]` test seams so a production host fails to compile if it reaches for them.

## Marked For Each Sequence runs (Decision 0070, increment 2, 2026-12-05)

Verified by `ForEachBodySequenceProductionRunTests` (AgentFramework). A definition marked `forEach.bodySequence` runs only through the ordinary runner funnel (`WorkflowRunner.ExecuteCoreAsync`), which applies `WorkflowValidator.ExecutionRefusal(definition, entry, grace)` before any event: ordinary entry plus a nonzero `SequenceAbandonGrace` only; controlled (all `LocalWorkflowRuntime` runs), checkpoint, resume, child and every internal-proof entry are refused by name. Publishing and the Agent executor and MCP broker no longer refuse a marked revision (they cannot know the entry or grace). Pitfalls: a failed or cancelled model call leaves `model.requested` unanswered, so reconciliation reports one unresolved Model item on the Agent (existing reader behaviour, not a Terminal run); the pass-frame token link is not what stops a sibling when a route fails (the run token does), so the scope-link mutation is caught only by a test that calls `FrameOwner.CancelFrame("each/N")`, not by a failing-sibling test; the abandon test must assert a leftover `:Admitted` ticket to catch an added `RevokeUnstarted`; a hung executor test needs a decorator that drops the invocation token, because the real executor races its model call against the token.
