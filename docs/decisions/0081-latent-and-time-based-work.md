# Decision 0081: Bounded Wait/Delay (latent) node

**Status:** PROPOSED, reviewed 2026-11-24. The review's prerequisites are met and its narrowed first slice (duration-only, bounded, non-resumable Wait) is implemented; see [Wait first slice implementation](#wait-first-slice-implementation-2026-11-24). Absolute deadlines, durable timers, and resumable waits remain unimplemented.

**Date:** 2026-11-24

## Context

The [capability matrix](../blueprint-capability-matrix.md) marks latent and
time-based work "Partial, intentionally bounded" and asks for durable wait
identity, timer authority, restart behavior, and evidence before any
timeline-like node. The [Unreal reference](../unreal-blueprint-reference.md)
says a Delay needs a durable wake condition, deadline, owner, persisted cursor
and post-restart behavior, and that a client timer is not a latent node. This
decision covers only a Delay-style node. Timelines, repeating timers, and
event-driven waits are out of scope.

## Confirmed current behavior

- **Approval waits** (`ControlledRun.WaitForApprovalAsync`, `ReleaseExecutionSlot`
  in `src/VisualAgentWorkflow.Hosting/ControlledRun.cs`): the run releases the
  shared execution permit, keeps its admission context, and ends on
  cancellation or shutdown. Restart marks unfinished runs interrupted and does
  not revive the hold ([approvals](../approvals.md), [run control](../run-control.md)).
  The durable identity is the `approval.requested` event: request ID, reserved
  invocation, and action fingerprint.
- **Pause**: paused continuations release the permit, keep admission capacity
  (at most 32 owned contexts), and are unblocked by cancellation. They are not
  durable across restart.
- **Bounded provider/tool waits**: `McpToolBroker` and the Studio provider
  stores use `CancelAfter` deadlines. The deadline is a host setting. A timeout
  after authorization is recorded as `tool.outcome-unknown`
  ([reconciliation](../run-reconciliation.md)).
- **Host-owned bounded waits**: `SequenceDrainOptions.AbandonGrace` is a single
  host-wide, positive, finite bound with a 24-hour maximum. Workflow authors
  and run input cannot set it. `WorkflowRunner` uses `Task.Delay` for the
  grace and `MonitorTimeoutAsync` chunks waits into spans of at most one day.
  Abandonment records `abandoned` outputs and a `run.outcome-unknown` root.
  See the 2026-11-24 sections of [0070](0070-bounded-array-iteration-contract.md).
- **Checkpoint recovery** ([checkpoint recovery](../checkpoint-recovery.md))
  admits only pure graphs. It rejects agents, MCP tools, and approvals before
  admission. No Delay node exists, and no durable timer source exists (see "TimeProvider seam" for the in-process clock seam).

## Options

1. **No Delay node.** Authors use approvals or host scheduling. No new risk,
   but Blueprint parity stays partial and there is no way to express a
   deliberate pause between side effects.
2. **In-process bounded Delay (recommended for a first slice).** A node holds
   the run in a durable-looking wait without durable resumption. It releases
   the execution permit, keeps admission capacity, and ends on deadline,
   cancellation, or shutdown. A restart interrupts the run, as approvals do.
3. **Durable timer resumed after restart.** Requires checkpoint recovery for
   graphs that contain agents and tools, which it does not support, plus an
   owner and wake store. Defer until that recovery policy exists.
4. **Polling or tick loop.** Rejected: unbounded evidence growth and no
   deterministic replay.

## Direction (proposed)

**Contract.** A Wait node takes an explicit finite duration or an absolute
UTC deadline from the graph, plus a node-local cancellation path. The
host-owned maximum (default and ceiling, configured like `AbandonGrace`)
rejects larger values at validation or admission, never by silent clamping.
The deadline is computed once, from a host-authorized `TimeProvider`, and
recorded. Run input is caller data and cannot extend the bound. There are no
ticks, polling, repeats, or timers outside the run's owned context.

**Wait identity.** `wait.requested` records the wait ID, node invocation, kind
(duration or deadline), requested value, resolved UTC deadline, and the host
bound applied. The wait ID is a stable host-generated reference. Settlement is
exactly one of `wait.elapsed`, `wait.cancelled`, or `wait.interrupted`.

**Restart.** The first slice does not require checkpoint recovery. Process loss
leaves `wait.requested` with no settlement. Reconciliation shows it as
unresolved, non-resumable, and not an external effect. The run is interrupted,
consistent with approvals. A resumable timer would need the checkpoint host to
accept this node, which stays gated.

**Concurrency.** A wait releases the execution slot like approvals and consumes
one admission context for its run. Parallel Fork/Join branches each hold one
wait inside the same context. The run-level maximum must bound the sum of
waits in series and the longest in parallel. Loop budgets count a wait body as
one iteration. A loop of waits needs a total wall-clock bound, not only an
iteration bound. In Sequence drain, a wait that does not settle before
`AbandonGrace` is `abandoned`, and its cancellation must be prompt because it
holds no external effect. It never produces `outcome-unknown` on its own, but
a sibling's unknown outcome still does.

**Evidence and compatibility.** Additive event kinds only. **Corrected
2026-11-24:** older readers do not fail closed. Every reader ignores an unknown
kind (see "Unknown event kind behavior"); fail-closed behavior would be new
work, not an existing property. Playback shows a pending wait and its deadline as recorded
data and never recomputes elapsed time from the current clock. No schema
version or capability gate is added, per repository policy.

**Test determinism.** An injected `TimeProvider` (fake clock) controls
advance. There are no sleeping tests. Required cases: elapse, cancellation
before and during, shutdown, deadline already past, bound exceeded, restart
with an unsettled wait, parallel waits, Sequence abandon, a Loop of waits,
File and SQLite playback, and older-reader behavior (currently: ignored, not rejected).

**Security.** The maximum, the time source, and any total-run wait budget are
host-owned. Workflows, MCP outputs, and run input cannot raise them.

## Evidence required

- A runner proof that the permit is released during a wait and reacquired
  after it, with the admission count unchanged.
- Journal tests for the event kinds, with an old-reader fixture pinning ignore-or-reject behavior (today: ignore).
- Reconciliation tests classifying a dangling wait as unresolved and
  non-resumable.
- Studio and playback tests showing the pending, elapsed, cancelled, and
  interrupted states.
- Authoring guidance and a user-guide update, kept distinct from future design.

## Open questions for the three-role review

1. Is an in-process, non-resumable first slice acceptable, or must Wait wait
   for checkpoint recovery of effectful graphs?
2. Should a wait consume admission capacity for up to the host maximum, or is a
   separate cap on concurrently waiting runs needed to prevent starvation of
   the 32 contexts?
3. Duration only, absolute deadline only, or both? How are past or
   clock-skewed deadlines handled?
4. What is the default and the ceiling of the host maximum, and must a
   run-level cumulative wait budget exist for Loops and Fork branches?
5. Should unsettled waits become `wait.interrupted` at restart, or only be
   inferred by reconciliation from the missing settlement?
6. Is an abandoned wait's claim of no external effect safe if the node is
   placed between a tool authorization and its outcome?
7. Is fail-closed old-reader behavior required to name the event kind, and does
   it need a documented minimum reader version?

## Review outcome (2026-11-24)

Three-role review (proponent, opponent, adjudicator). **Ruling: defer.** Option
2 is the right shape, but the proposal as written is not accepted. Ship
prerequisites first, then a narrowed duration-only slice.

**Claims verified (read-only):**

- True: the "unknown event kind" playback error does not exist. The only
  related code is `ParallelCollaborationJournalValidation.cs:87,303`, which
  rejects unknown kinds inside the collaboration region only. (Refined: those
  defaults are unreachable for any kind outside its fixed list, because events
  are pre-filtered by `IsCollaborationEvent`.) Fail-closed
  old-reader behavior for new kinds is unproven, so the "Evidence and
  compatibility" paragraph above is unverified and must not be relied on.
- True at review time (since addressed for the run path, see "TimeProvider seam"): no `TimeProvider` exists in `src` or `tests`. `DateTimeOffset.UtcNow`
  is called directly in 22 places (for example `ControlledRun.cs:47,90,146,192`).
  An injected clock is a cross-cutting refactor, not a node-local detail.
- True: `WaitForApprovalAsync` (`ControlledRun.cs:182-225`) allows exactly one
  pending approval (`:191`). Per-Fork-branch waiting is not supported by that
  path, so the Concurrency paragraph overreaches.
- True: runs are capped at 32 (`LocalWorkflowRuntime.cs:35,142`). A waiting run
  keeps its slot, so 32 waits saturate the host. A waiting-run cap and a
  cumulative budget are requirements.
- Resolved in the proponent's favor: checkpoint exclusion is an allowlist of
  deterministic node types (`WorkflowCheckpoints.cs:238-246`), so a new Wait
  type is rejected by default. A regression test is still required, and Wait
  inside Loop/Sequence frames stays out of scope.
- Not verified as a defect: the tool-authorization placement concern
  (open question 6) follows from the existing `tool.outcome-unknown` model and
  is handled by a placement restriction below.

**Prerequisites, in order:**

1. A test proving how readers (File, SQLite, playback, reconciliation) treat an
   unknown event kind, plus any code change needed to make it fail closed.
   Document the minimum reader version.
2. A `TimeProvider` seam for run timing, with fake-clock tests. Waits measure
   duration on the monotonic clock (`TimeProvider.GetTimestamp`); the recorded
   wall-clock deadline is informational only.
3. A checkpoint-rejection test for a Wait node.

**Exact first slice (after the prerequisites):**

- Duration-only Wait; absolute deadlines are cut. Duration is graph-authored
  and validated at admission against a host per-wait cap (<= 24h, configured
  like `AbandonGrace`). No silent clamping; run input cannot alter it.
- Allowed only on top-level paths: no Sequence, Loop, Fork/Join, subworkflow,
  and not between a tool authorization and its outcome.
- Host-owned cumulative per-run wait budget, and a global waiting-run cap well
  below 32 (the default must leave admission headroom for non-waiting runs).
- Reuse the approval path: `wait.requested` (wait ID, invocation, duration,
  monotonic start, host bound) recorded under the gate lock, release the
  execution slot, await with cancellation, then settle with exactly one of
  `wait.elapsed`, `wait.cancelled`, `wait.interrupted`; reacquire the slot
  before the node completes. Pause, stop, cancel, and elapse races are decided
  by the gate lock: the first recorded settlement wins, and tests cover each.
- Restart leaves `wait.requested` unsettled; reconciliation reports it as
  unresolved and non-resumable.

**Open questions resolved:** 1 yes (in-process, non-resumable); 2 yes, a
separate waiting-run cap; 3 duration only; 4 24h per-wait ceiling plus a
cumulative per-run budget, both host-owned; 5 inferred by reconciliation, with
`wait.interrupted` recorded only on a clean shutdown; 6 forbidden placement;
7 yes, the reader must name the kind and the minimum version is documented.

No change to the capability matrix or roadmap is needed: both still call the
work proposal-only.

## Unknown event kind behavior (2026-11-24)

Characterization tests feed `future.unknown-kind` and a realistic additive
"requested" kind to each reader. **Update 2026-11-24:** `wait.*` is now a recognized kind (see the implementation section),
so those tests use `future.requested` for the still-unrecognized case; the table describes behavior for any kind a
reader does not name. **No reader rejects or crashes on an
unknown kind; all ignore it.** The earlier claim that older readers "fail
closed on unknown kinds" is disproved. No code was changed: nothing crashes
or misclassifies run status or terminal state.

| Reader | Behavior | Tests |
| --- | --- | --- |
| `RunSnapshot.Status` / `IsTerminal` | Ignore. An unknown kind alone gives `running`; it never changes completed, failed, paused, suspended or waiting-approval. | Core `UnknownEventKindTests`: `Unknown_event_kind_leaves_run_status_running_and_non_terminal`, `..._does_not_change_terminal_pause_suspension_or_approval_status`, `..._as_the_only_event_is_running_not_queued` |
| `WorkflowWorkEvidence` (reconciliation work) | Ignore. An unsettled `wait.requested` is never reported as unresolved work. | `Unknown_event_kind_is_ignored_by_work_evidence`, `Unsettled_unrecognized_requested_kind_is_not_reported_as_unresolved_work_until_a_reader_names_it` |
| `WorkflowApprovalEvidence` | Ignore. | `Unknown_event_kind_is_ignored_by_pending_approval_projection` |
| `SequenceEvidence`, `VariableEvidence`, `WorkflowCallEvidence` playback | Ignore (kind filters or fall-through); an unknown-only history yields no playback. | `..._ignored_by_sequence_playback`, `..._ignored_by_variable_playback`, `..._ignored_by_workflow_call_playback` |
| Loop checkpoint frame (`WorkflowCheckpointFrame.Validate`) | Not interpreted, but hashed into the evidence prefix, so a frame cannot validate against a prefix lacking it. | `Unknown_event_kind_is_covered_by_loop_checkpoint_evidence_hash_but_not_interpreted` |
| `FileRunJournal` and `SqliteWorkflowRunStore` write/read | Accept and round-trip. Only blank kinds, bad sequence, or events after a terminal are rejected, for every kind. | Hosting `UnknownEventKindTests`: `..._accepted_persisted_and_read_back_by_run_stores`, `..._after_a_terminal_outcome_is_rejected_like_any_other_kind`, `Blank_event_kind_is_rejected_by_run_stores_but_unknown_nonblank_kind_is_not` |
| `ParallelCollaborationJournalValidation` | Ignore outside its fixed kind list, including `parallel.collaboration.*` kinds it does not list. | covered by the blank-kind test above |
| `WorkflowRunReconciliation.Assess` | Ignore. A run ending `run.interrupted` with an unsettled `wait.requested` is `Terminal` with zero unresolved work. After a saved suspension, an unknown kind yields `EvidenceAdvanced` and is not resumable. | `Unknown_event_kind_is_ignored_by_reconciliation_and_terminal_status_still_wins`, `..._after_a_saved_suspension_makes_evidence_advanced_and_not_resumable` |
| `WorkflowRunViewer` (Blazor) | Render with the raw, HTML-escaped kind in the recorded-events table; node state ignores it. | `Unknown_event_kind_is_rendered_with_its_raw_kind_by_the_recorded_viewer` |
| `ParallelJoinEvidence` playback | Ignore by source reading (falls through the kind checks); after a root terminal any late event is rejected, whatever its kind. Not separately tested. | none |

**Consequences for Wait.** Ignore-by-default is a compatibility hazard: an old
reader sees an unsettled `wait.requested` as no work at all, so reconciliation
from an older build would not flag it as unresolved. Wait therefore needs
either a reader that names the kind in `WorkflowWorkEvidence` (as the proposal
already requires) or an explicit fail-closed reader check added in the same
change, together with a documented minimum reader version. Adding a new
`UnresolvedWorkKind` also needs care: `HttpWorkflowRunObserver` treats an
undefined enum value as an invalid report. Prerequisite 1 is now met for
characterization only; fail-closed behavior remains unbuilt.

## TimeProvider seam (2026-11-24)

Prerequisite 2 is met only for the sites below. There is no behavior or
serialized-value change: every owner defaults to `TimeProvider.System`,
resolved once. Public surface is additive only: `LocalWorkflowRuntime` and
`CheckpointWorkflowHost` gain overloads with a required `TimeProvider`
parameter (existing constructors are unchanged, and the pinned-signature tests
still pass), `MarkUnfinishedAsInterrupted(store, clock)` is a new overload, and
`WorkflowRunner` takes an internal `Clock` init property. Internal owners take
optional parameters. The clock overload of `LocalWorkflowRuntime` does not
combine with `SequenceDrainOptions`.

**Reads from the provider (event or evidence timestamps, deadlines):**

- `ControlledRun`: control events, breakpoint events, approval request time
  and approval event timestamps.
- `WorkflowRunner`: root event timestamps (`SequencedExecutionEventWriter`,
  structured-proof and checkpointed emitters), the collaboration deadline and
  its timeout monitor (`Task.Delay(delay, clock, ...)`), the Sequence
  `AbandonGrace` delay, and child workflow runners.
- `LocalWorkflowRuntime`: the queue-full failure event, restart interruption
  (`MarkUnfinishedAsInterrupted(store, timeProvider)`), and the provider handed
  to each `ControlledRun` and `WorkflowRunner`.
- `CheckpointWorkflowHost`: checkpoint-captured and suspended events.

**Intentionally not on the provider:**

- Diagnostics: `Stopwatch` in `AgentNodeExecutor`.
- Metadata, not run timing: revision `CreatedAt`, Studio project and catalog
  timestamps, and the reconciliation-decision timestamp.
- `FileRunJournal.MarkUnfinishedAsInterrupted()` (the store's own method) and
  `SequenceRunnerProof`, a test proof.
- `DemoMcpServer` `Task.Delay`, a demo fixture.
- Provider and tool `CancelAfter` deadlines and collaboration channel waits.

Tests use a deterministic manual `TimeProvider` (no new package): timestamps
equal the fake clock and move only when it is advanced, and the collaboration
timeout fires only on `Advance` with no sleeping. The Wait node must still use
`GetTimestamp` for monotonic duration; the seam does not add that yet.

## Wait first slice implementation (2026-11-24)

The slice the review ruled for is implemented as `core.wait`, schema 2.0 only. This section lists every sub-decision
made while implementing it, why, and what was deferred. It does not change the review ruling. Items marked
**limit** are deliberate restrictions, not bugs.

### What shipped

- **Node.** `core.wait` (`NodeTypes.Wait`, type version `1.0.0`): one execution input `execute`, one execution output
  `then`, no data pins. Configuration is `wait.durationMilliseconds`, an integer from 1 to 86,400,000 (24 hours). The
  activation passes through: the node's result is the text it received, and downstream data comes from data edges as
  for any execution node.
- **Evidence.** `wait.requested` then exactly one of `wait.elapsed`, `wait.cancelled`, `wait.interrupted`, all on the
  Wait node's invocation. `ExecutionEventKinds` names them.
- **Host gate.** `IWorkflowWaitGate` (Core) is implemented by the Hosting `ControlledRun`. `LocalWorkflowRuntime` takes
  a new `WorkflowWaitOptions` overload.
- **Authoring.** Studio palette entry "Wait" and an inspector duration field. No other Studio authoring.

### Sub-decisions

| # | Decision | Why |
| --- | --- | --- |
| 1 | **Schema 2.0 only**; `wait.schema` rejects it elsewhere. No `WorkflowSchemaVersions` constant. | 2.0 derives its node families from the contract catalog. Historical schemas are frozen. The descriptor's `MinimumSchemaVersion` is 2.0 as well. |
| 2 | **Duration in milliseconds, an `integer`, not a data pin.** It is node configuration, not a value from run input. | Run input is caller data and must never extend a bound. A graph-authored constant is reviewable and hashed with the revision. |
| 3 | **Fixed ceiling 24 h in Core; the host may only tighten it.** `wait.duration` rejects 0, negatives, and values over 24 h in `WorkflowValidator`. | Validation is host-independent. The ceiling is a constant, not a setting. |
| 4 | **Host options `WorkflowWaitOptions`:** per-wait maximum default 1 h (ceiling 24 h), cumulative per-run budget default 2 h (at least the per-wait maximum, ceiling 24 h), waiting-run cap default 4 (1 to 16). Invalid options throw at construction. | Safe small defaults, fail-closed construction, headroom below the 32-run admission limit. |
| 5 | **Over-bound is rejected at admission, never clamped.** `LocalWorkflowRuntime` checks `WorkflowWaitOptions.Check` before it creates a run and throws `WorkflowWaitAdmissionException` (an `ArgumentException`, so Studio's existing 400 mappings apply and no run record exists). `ControlledRun` repeats the checks as defense in depth. | Review ruling. Defense in depth covers a gate used outside the runtime. |
| 6 | **The cumulative budget is a static sum of the definition's Wait durations.** | A Wait cannot sit in a loop, branch, or Sequence output, so each runs at most once. The sum is a sound upper bound, so admission can decide it. `ControlledRun` still tracks the running total. |
| 7 | **The waiting-run cap is applied at admission, not at the wait.** A run whose definition contains any Wait counts against the cap from admission until its context is released. An over-cap start records a `run.failed` ("at most N concurrent runs that contain a Wait node") and queues nothing. Runs without a Wait are unaffected. | Failing mid-run after side effects, or blocking while holding a context, would be worse. A static count is deterministic. **Limit:** a Wait-capable run counts even before it reaches its Wait or on a branch that never waits. |
| 8 | **Placement rule: top-level execution paths only.** The validator rejects a Wait that is execution-reachable from a Sequence output, a Loop or For Each `body` pin, or a Fork branch pin. Reaching a Loop or For Each through `feedback` ends the walk. A Join continues the walk only when its Fork is itself inside a region, so a Wait after a top-level Fork/Join is legal and a Wait after a Join nested in a loop body is not. A Wait in a child workflow definition is rejected by the calling workflow (`wait.placement` at the child path). | Implements the review's placement ruling by reachability, not by node-type allowlist. Fork and loop bodies hold concurrent or repeated work, so a single wait budget and one-at-a-time slot release do not hold there. |
| 9 | **Tool authorization window: satisfied by construction, no extra rule.** The window between `tool.authorized` and its outcome is inside one MCP tool node's execution. A top-level path runs one node at a time, and everything concurrent (Fork branches, Sequence outputs, loop bodies) is excluded by the placement rule. An Approval must immediately precede its tool (`approval.target`), so a Wait cannot sit between them. Test: `A_wait_cannot_sit_between_an_approval_and_its_tool_so_it_never_overlaps_an_authorization_window`. | Review open question 6, answered without a new adjacency check. **Limit:** the argument rests on the single-token top level. If concurrent top-level activation is ever added, this must be re-reviewed. |
| 10 | **Topology profiles may reject other combinations.** Core adds Wait to the unified plain-graph profile only through the contract catalog. The Sequence, Loop, and Fork profiles validate with their own node allowlists, so a top-level Wait in a workflow that also contains those regions can still be rejected by that profile. | Not widened, to keep this slice from reopening those proofs. **Verified (validation only):** a Wait after a For Each validates; a Wait before one is rejected by the loop profile (`loop.feedback.root`), not by a `wait.*` rule. **Not verified:** the Sequence and Fork profiles with a Wait, and any mixed graph at runtime; only the plain top-level graph is executed in tests. |
| 11 | **Clock.** The duration is measured by `Task.Delay(duration, TimeProvider, token)`, a `TimeProvider` timer, and the settlement records `elapsedMilliseconds` from `GetTimestamp`/`GetElapsedTime` (monotonic). `deadlineUtc` is `GetUtcNow() + duration` at request time, for display only, and nothing reads it back. Playback shows the recorded deadline and never a current-clock countdown. | Review ruling. A wall-clock jump cannot lengthen or shorten a wait. |
| 12 | **The wait capability is an optional interface, `IWorkflowWaitGate`,** next to the execution gate, not a member of `IWorkflowExecutionGate`. | Existing gate implementers stay source and binary compatible. `IWorkflowApprovalGate` already sets the pattern. |
| 13 | **Fail closed in the runner, before any event.** `WorkflowRunner` throws `InvalidOperationException` ("...did not provide a wait coordinator (IWorkflowWaitGate)...") from its preflight, after validation and before the run starts, when the definition contains a Wait and the gate is missing or not a wait gate. The node-level check repeats it. | A host that cannot wait must refuse before side effects, not fail halfway through. |
| 14 | **The host re-derives the duration.** `ControlledRun.WaitAsync` reads the node's configuration from the captured header definition and rejects a request that names another node or duration. | The runner is not trusted to extend a wait. |
| 15 | **Request recording order.** Under the gate lock: create the timer, record `wait.requested`, register the wait, release the execution slot, then acknowledge any pending pause. Data: `waitId`, `nodeId`, `durationMilliseconds`, `deadlineUtc`, `bound` (`perWaitMaximumMilliseconds`, `cumulativeBudgetMilliseconds`, `cumulativeRequestedMilliseconds`). | The timer exists before the request is visible, so a recorded request always has a live timer. Tests need no real delay. If recording fails, the timer is cancelled. |
| 16 | **Only one wait at a time per run** (`A wait is already pending`). | Top-level execution is serial, so a second concurrent wait is a bug. |
| 17 | **Settlement winner.** One waiter records the settlement under the gate lock, guarded so only one is ever written. The timer task decides which: if it completed successfully before cancellation was observed, `wait.elapsed` wins (and a later cancel ends the run at the next boundary); otherwise stop, cancel, or `Cancel()` gives `wait.cancelled`, and a token cancelled with no cancel request (host shutdown) gives `wait.interrupted`. | Deterministic with a fake clock: `Advance` then `Cancel` is elapsed, `Cancel` then `Advance` is cancelled. The task state decides, never thread timing. A cancel arriving after elapse can complete the node normally or throw at the reacquire boundary, depending on scheduling. Both leave `wait.elapsed` as the only settlement. |
| 18 | **Reacquire before settle completes the node.** After settlement, the node reacquires the execution slot through the existing boundary path with breakpoint evaluation off. | Review ruling. Without the flag, a breakpoint on the Wait would hit again after the wait. |
| 19 | **Pause during a wait.** The pause is acknowledged at once (`run.pause-requested`, `run.paused` with the Wait node as boundary), exactly as for an approval wait. **The clock does not pause.** When the timer elapses, `wait.elapsed` is recorded, and the node then holds at the reacquire boundary until `Resume`. Cancel while paused settles `wait.cancelled`. | The wait is host time, not the run's. A paused run must not shorten or stretch recorded wait semantics. The held-after-elapse state is shown by the paused run status. |
| 20 | **Stepping.** `WorkflowDebugging.SupportsNodeStepping` is false for any workflow containing a Wait. Breakpoints before the Wait stay supported. | A step admits one node and pauses at the next boundary; a node that releases and reacquires its slot has no single such boundary. |
| 21 | **Restart.** Process loss leaves `wait.requested` with no settlement. On restart `MarkUnfinishedAsInterrupted` ends the run, and reconciliation reports unresolved work. `wait.interrupted` is recorded only on a clean shutdown (the host cancelled the run token). | Review resolution of question 5. |
| 22 | **Reconciliation: no new enum value.** `WorkflowWorkEvidence` reports an unsettled `wait.requested` as `UnresolvedWorkKind.Node` correlated by `waitId` (`CallId`), state `AwaitingOutcome`, in addition to the node's own `node.started` entry, as an approval does. A request or settlement without a `waitId` marks correlation incomplete, and a settlement without an ID never closes the node's own entry. The run is `UnresolvedWork` and `CanResume` is false. | `HttpWorkflowRunObserver` rejects an undefined `UnresolvedWorkKind`, so a new value would make a newer server unreadable by an older client. A test pins the enum names. |
| 23 | **Older readers.** A reader without this change still ignores `wait.*` (see "Unknown event kind behavior"). Its reconciliation still reports the node's own `node.started` as unresolved Node work, so an old reader does see a restarted wait as unresolved, but not the separate wait entry. No fail-closed reader check and no minimum reader version were added; both remain a deferred decision for the next additive kind. | A fail-closed reader would reject whole histories. The unknown-kind characterization tests now use `future.requested`, so the still-unnamed-kind hazard stays pinned. |
| 24 | **Checkpoint.** `ValidateCheckpointGraph` rejects a Wait explicitly, before the shape checks. The allowlist already rejected it by default. | Review prerequisite 3, and a clearer message than a shape failure. |
| 25 | **Playback.** `WorkflowRunViewer` shows "Waiting", the recorded duration, and the recorded deadline (`display only`) for a pending wait, and "Wait elapsed", "Wait cancelled", or "Wait interrupted by host shutdown" afterwards. The recorded-events table keeps the raw kind. | Review: a readable label, no clock-derived value. |
| 26 | **Studio.** Palette entry "Wait" (flow category) creates a 1,000 ms Wait. The inspector's duration field passes the typed integer through unclamped. An out-of-range value is refused by the existing draft validation and the old value stays. | "Rejected, never clamped" applies in the editor as well. |
| 27 | **Placement fails closed without an edge table.** If `ExecutionConnections` is null and the definition holds a Wait together with any Sequence, Loop, For Each, Fork, Branch, Join, Loop body or Break node, every Wait is reported as `wait.placement`. | The walk cannot prove a Wait is top-level without edges. A genuine schema 2.0 graph keeps its edges there (tested). |
| 28 | **Settlement is attempted whenever the journal is writable.** The waiter's settlement no longer skips a disposed run, and `Dispose` itself settles a pending wait as `wait.interrupted`, so a live journal does not keep an unsettled request. Settlement errors are swallowed and never mask the cancellation. | Review finding. **Remains unsettled, by design:** a request whose journal append fails or whose journal already holds a terminal event; the request then reconciles as unresolved Node work. Process loss is the same case. |

### Deferred (not built)

- Absolute deadlines and any wall-clock wake condition (the review cut them).
- Durable timers and resumption after restart, and any checkpoint admission for Wait.
- Waits in Fork/Join branches and Sequence outputs. (Loop and For Each bodies shipped on 2026-11-25; sub-workflows on 2026-11-30.)
- A Studio setting for the host bounds. They are constructor options on `LocalWorkflowRuntime`; `AddLocalWorkflowRuntime`
  uses the defaults.
- Fail-closed reader behavior for unrecognized kinds and a documented minimum reader version.
- A Wait that carries data (a pass-through data pin). The activation text passes through; no data pin exists.
- Exposing the host bounds or the waiting-run count to clients or operators.
- Retry or "extend wait" controls, and any user-visible countdown.

### Verification

Core `WaitNodeTests`, AgentFramework `WaitExecutionTests`, and Hosting `WaitViewerTests` plus
`UnifiedEditorRenderingTests`. None of them sleep for a wait: `ManualTimeProvider` controls the clock. They poll the
journal in real time only to observe that a background run reached a recorded event. Not verified: Studio in a
real browser, keyboard and screen-reader behavior of the new inspector field, restart of a real process, and the
mixed-region graphs in sub-decision 10.

## Wait placement review outcome (2026-11-25)

Adjudication of a proponent/opponent review on extending `core.wait` beyond top-level paths. Claims were checked against
the code at commit 6c0bfeec.

### Claims verified

| Claim | Verdict | Evidence |
| --- | --- | --- |
| The cumulative budget check is racy across the unlocked tail of `WaitAsync`. | **False.** | `ControlledRun.WaitAsync` checks `activeWaitId`, the per-wait maximum, and `cumulative + ms > budget`, then increments `cumulativeWaitMilliseconds` and sets `activeWaitId`, all inside one `lock (gate)` (about lines 271-302). The budget is reserved before the timer is awaited and is never released on cancel. A second wait throws instead of racing. Atomicity only becomes a question once a second concurrent wait is allowed. |
| The runtime budget check is already dynamic. | **True.** | It compares the running total, not the static sum. |
| The static `Check` is a sum over Wait nodes. | **True.** | `WorkflowWaitOptions.Check` sums node durations once. Its doc comment relies on "each Wait runs at most once". Changing that meaning is a real edit, not a relaxation. |
| A loop body is strictly sequential. | **True for a body without a Fork.** | The runner has no `Task.WhenAll` or parallel dispatch. A Fork inside the body stays a rejected region. The loop bound is `WorkflowLoopLimits.MaximumIterations` = 16, with 1,024 total body passes per run. For Each is capped at `WorkflowJsonArrayLimits.MaximumItems` = 64. |
| Holding a wait slot for up to 24 hours is a new risk. | **Overstated.** | Run waiting is already capped by the host cumulative budget (default 2 hours, ceiling 24 hours), enforced dynamically. Multiplying by iterations does not raise that cap. It only changes where rejection happens. |
| The wait event carries scope or iteration. | **False.** | `RecordWait` passes only `NodeId` and `InvocationId`. The payload has `waitId`, `nodeId`, and durations. The runner has `received.LoopIteration` at the call site (WorkflowRunner.cs ~3123) but `WorkflowWaitRequest` does not carry it. |
| The sub-workflow waiting-run cap bypass is real. | **Not today, real if relaxed.** | `ContainsWait` scans only the top-level `Nodes`, but `WorkflowValidator` (line ~70) rejects any child Wait with `wait.placement`. The bypass appears only if that rejection is lifted without making `ContainsWait` recurse. |
| Sequence outputs run concurrently. | **Not established.** | No parallel dispatch was found. Sequence output order is not documented as strictly serial, so a pure relaxation is unproven. `RecordWait` also loses scope (no scope parameter, unlike approval evidence). |
| Fork is blocked by the single slot. | **True.** | `activeWaitId is not null` throws. `RequestPause` acknowledgement while sibling branches run is untested. |

### Ruling

| Placement | Decision |
| --- | --- |
| (2) Loop / For Each body | **Implement now, sequential only.** |
| (4) Sub-workflow | **Defer.** |
| (3) Sequence output | **Defer.** |
| (1) Fork/Join branch | **Defer.** |

### First slice: Wait in a Loop or For Each body

1. `WorkflowWaitPlacement.NodesInsideRegions`: Loop and For Each `body` no longer opens a region. Sequence, Fork, Branch, and Join still do. A Wait reachable through a Sequence or Fork that sits inside a loop body stays rejected. The fail-closed no-edge-table branch no longer counts Loop, For Each, Loop body, or Break as region nodes.
2. `WorkflowWaitOptions.Check`: for each Wait, compute a provable execution bound. The bound is the product of the enclosing Loop `MaximumIterations` values (at most 16 each), or 64 for an enclosing For Each, capped by the 1,024 body-pass ceiling. Add `duration x bound` to the sum. A Wait whose bound cannot be proven is rejected with `wait.budget`. `wait.bound` (per-wait maximum) is unchanged. Update the doc comment.
3. Wait events gain `loopIteration` (from the runner, passed on `WorkflowWaitRequest`), without changing existing fields. Distinct `waitId` per iteration already holds.
4. Tests: accept a Wait in a Loop and in a For Each body; reject a Wait in a Loop inside a Fork or Sequence; reject at admission when `duration x bound` exceeds the budget; budget exhaustion at runtime still throws at iteration N+1 if the static bound is bypassed with a smaller host budget; stop, cancel, and break mid-loop settle the pending wait exactly once; repeated waits get distinct `waitId` and the `loopIteration` value; the waiting-run cap and `HoldsWaitCapacity` are unchanged.
5. Update decision 0081 sub-decision 10, the Deferred list, the roadmap, and the user guide in the same change.

### Prerequisites for the rest, in order

1. Carry a scope id (and `loopIteration`) on `WorkflowWaitRequest` and in `RecordWait`; add scope-evidence tests. Needed by (3) and (1).
2. Make `WorkflowWaitOptions.ContainsWait` recurse into expanded child definitions. Needed by (4) before the validator rejection is lifted.
3. Replace the single `activeWaitId` slot with per-wait state: a keyed dictionary of pending waits, each with its own settle action, and an atomic reserve-then-release budget (release on cancel, or document that cancel consumes it). Needed by (1).
4. Prove or document Sequence output ordering, then relax placement for (3) with scope-id evidence and an authorization-to-outcome test for tool nodes.
5. For Fork: define pause acknowledgement while sibling branches run, settlement of all pending waits on stop, and the per-run budget under concurrency.
6. For (4): lift the child-Wait rejection only after step 2, validate `request.NodeId` against the child definition, and test the 32-run cap with a child Wait.

Not verified here: no dotnet was run; findings come from reading code only.

## Wait in loop bodies implementation (2026-11-25)

Implements the first slice ruled in "Wait placement review outcome (2026-11-25)": `core.wait` may sit in a Loop body or a
For Each body, sequential case only. Sequence output, Fork/Join branch, and sub-workflow placement stay rejected. This section
lists the sub-decisions made while implementing it. It supersedes sub-decisions 6, 8, 10 and the "waits in loops" deferral
above only where stated.

| # | Decision | Why |
| --- | --- | --- |
| 1 | **Placement.** A Loop or For Each `body` pin no longer opens a rejected region in `WorkflowWaitPlacement.NodesInsideRegions`. Sequence outputs and Fork pins still do. A Wait reachable from a Fork branch or Sequence output stays rejected even when that Fork or Sequence sits inside a loop body. | Ruling item 1. |
| 2 | **A Join of a Fork nested in a loop body still continues the rejected Fork region**, so a Wait after such a Join stays rejected (the existing test is unchanged). A Join of a top-level Fork still does not. | Keeps the previous rule that concurrency in a body is not made legal by this slice. |
| 3 | **"Feedback path" reading.** Reaching a Loop or For Each through `feedback` ends the walk, as before. A Wait whose `then` feeds `feedback` directly is an ordinary body node and is accepted. Nothing past the feedback pin is considered part of the body, so a Wait after the loop's `done`/`completed` pin is top-level (bound 1). | The body must end at `feedback`; rejecting that case would make a Wait unable to be the last body node. |
| 4 | **Fail-closed no-edge-table branch.** Loop, For Each, Loop body and Break are removed from the region-node set (ruling item 1). That is safe because the static budget now fails closed for them: without edges `ExecutionBounds` returns "unprovable" for every Wait when any Loop or For Each exists, so `Check` rejects with `wait.budget`. The branch is still fail-closed for Sequence, Fork, Branch and Join. | A genuine schema 2.0 graph always has edges; this only matters for malformed input. |
| 5 | **Loop profile.** The unified loop profile's body-node allowlist (`loop.body.node`) now includes `core.wait`. Without it the validator rejected every Wait in a body regardless of placement. Nothing else in that profile changed. | The profile is a separate gate from placement (sub-decision 10 characterized this). |
| 6 | **Static budget.** `WorkflowWaitOptions.Check` charges each Wait `duration x bound`. `WorkflowWaitPlacement.ExecutionBounds` computes the bound as the product, over every Loop or For Each whose body reaches the Wait, of `Loop.MaximumIterations` (1 to 16) or `WorkflowJsonArrayLimits.MaximumItems` (64), capped by `WorkflowLoopLimits.MaximumTotalBodyPassesPerRun` (1,024). A Wait after an inner loop is charged by the outer loop only; nested loops multiply. This replaces sub-decision 6's "each Wait runs at most once". | Ruling item 2. |
| 7 | **Unprovable bound is rejected, not clamped.** A Loop with a missing or out-of-range `MaximumIterations`, or a definition with loops but no edge table, gives `wait.budget` at `nodes.<waitId>`. The per-wait `wait.bound` check is unchanged. | Fail closed. |
| 8 | **For Each is charged at the 64-item ceiling**, not the actual array length. The array can come from run input, so the actual length is not provable at admission. A For Each Wait of `d` ms therefore needs a budget of at least `64 x d`. | The only sound static bound. A host that wants longer per-item waits must raise its budget (at most 24 h). |
| 9 | **Runtime backstop unchanged.** `ControlledRun.WaitAsync` still checks the running cumulative total inside `lock (gate)` before reserving. A test bypasses admission and shows the over-budget wait fails with the budget error without a `wait.requested` event. The waiting-run cap and `HoldsWaitCapacity` are unchanged. | Ruling; defense in depth. |
| 10 | **Evidence.** `WorkflowWaitRequest` gains optional `LoopIteration` and `ScopeId`. Inside a loop body the runner sets them from the activation frame: `LoopIteration` is the same 1-based `received.LoopIteration` used by variable evidence, and `ScopeId` is the same scope the node's own events use (for example `loop/2`, or `each/3`). The `wait.requested` and settlement payloads gain a trailing `loopIteration` property and the event carries `ScopeId`. A top-level wait omits both: its payload is byte-identical (property order tested). | Ruling item 3; `RecordWait` now takes the scope from the request. |
| 11 | **Distinct `waitId` per iteration** (a new GUID each request). Reconciliation correlates by `(invocation, waitId)` and needed no change: a test shows two iterations where only the unsettled one is unresolved. | Existing behavior, now pinned. |
| 12 | **Viewer.** Because in-loop wait events are scoped, `WorkflowRunViewer` no longer limits wait playback to root-scoped events. The latest wait event of the node decides its state, and a pending wait shows `· iteration N` after its duration. A settled earlier iteration never hides a pending later one. | Otherwise the loop-body wait would show no state at all. |
| 13 | **Still rejected, now with a loop containing a Wait:** node stepping (`SupportsNodeStepping` is false) and checkpoint recovery (`ValidateCheckpointGraph` rejects Wait nodes). Asserted for a Loop and a For Each. | Review prerequisite 3 and sub-decisions 20 and 24 still hold. |
| 14 | **Pause mid-loop.** Pause during an iteration's wait behaves as before: acknowledged at once, the clock keeps running, the node holds at the reacquire boundary after the elapse, and Resume continues with the next iteration. Cancel settles that iteration's wait as `wait.cancelled` exactly once and starts no further wait. A clean shutdown settles it as `wait.interrupted` once. A Break after a wait (For Each) ends the loop with every wait settled once. | Tested with `ManualTimeProvider`, no sleeps. |

### Still deferred

Waits in Sequence outputs, Fork/Join branches, and sub-workflows (prerequisites 1 to 6 of the review outcome, except that the
scope-carrying request of prerequisite 1 now exists for the loop case); a Wait behind a Fork or Join inside a loop body;
actual-array-length budgeting for For Each; durable timers.

### Verification

Core `WaitNodeTests`, AgentFramework `WaitInLoopExecutionTests`, and Hosting `WaitViewerTests`. Not verified: Studio authoring of a
Wait inside a loop body in a real browser, and mixed graphs (Sequence or Fork profiles) with a loop-body Wait at runtime.

## Wait per-wait state (2026-11-25)

Implements prerequisites 1 to 3 of "Wait placement review outcome (2026-11-25)" as groundwork only. No placement rule changed:
`WorkflowWaitPlacement.NodesInsideRegions` and the validator still reject a Wait in a Sequence output, a Fork/Join branch, and a
sub-workflow (`wait.placement`), and every single-slot behavior reachable today is unchanged.

| # | Decision | Why |
| --- | --- | --- |
| 1 | **Per-wait state in `ControlledRun`.** The single `activeWaitId` and `settleActiveWait` are replaced by a dictionary keyed by `waitId`, each entry holding its own settle action, all under the existing `lock (gate)`. A settle action removes its own entry and records one settlement, so settlement is exactly-once per wait. The timer task of a wait settles only its own `waitId`. `Dispose` settles every pending wait as `wait.interrupted`. | Prerequisite 3. |
| 2 | **Internal concurrency limit, default 1.** `ControlledRun.ConcurrentWaitLimit` (internal, init-only) is the number of waits that may be pending at once. At the default the second wait still throws `A wait is already pending.` The only places that can set it are tests. A future slice raises it. | Keeps behavior byte-identical; no host option or public API. |
| 3 | **Budget reservation is atomic with registration.** The pending-count check, per-wait maximum, cumulative check, journaling of `wait.requested`, the cumulative increment and the dictionary insert happen in one critical section. A request that cannot be journaled reserves nothing. A wait that elapses, is cancelled or is interrupted keeps its reservation (consumed): the run is stopping or the time was spent. Releasing on cancel was considered and rejected because nothing can reuse the budget after a stop and releasing would make the total depend on settlement order. | Review prerequisite 3 allowed either; this is the simpler invariant. |
| 4 | **In-flight is a count, not a bool.** `inFlightNodes` replaces `inFlight`. An ordinary boundary ends the caller's previous node and starts its next, so the count is unchanged for a sequential run. A wait or approval request leaves the count. Its reacquire boundary does not leave it again (`releasesInFlight: false`), so it never consumes a sibling's count. A sibling branch start is a different event: the internal `WaitForBranchStartAsync` adds one. Nothing calls it outside tests today. | Pause acknowledgement needs to know whether any sibling is executing. |
| 5 | **Pause acknowledgement.** `RequestPause`, a wait or approval request, and a boundary acknowledge the pause (record `run.paused`, release the shared execution slot) only when `inFlightNodes` is zero. The last node to reach a boundary or enter a wait acknowledges. Earlier nodes at a boundary hold until Resume without acknowledging. Pending waits do not block the acknowledgement (the clock keeps running while paused, as in sub-decision 14 of the loop slice). The execution slot is also not released at a wait while a sibling still runs. | Prevents "paused" being reported while a sibling executes. |
| 6 | **Scope and iteration evidence.** `WorkflowWaitRequest` already carries `ScopeId` and `LoopIteration`, and `RecordWait` already writes `ScopeId` from the request for the request and the settlement. A test drives two concurrent requests with `fork/...` and `sequence/...` scopes and shows each event keeps its own scope and that only the loop-iteration request carries `loopIteration`. The scope string conventions for Sequence and branch scopes remain owned by the runner when those placements are enabled. | Prerequisite 1 is satisfied for the carrier. |
| 7 | **The reacquire boundary scope is captured per wait.** It was read from the shared `waitingForScope` field after the timer; it is now read under the lock at registration. | A shared field is wrong once two waits are pending. |
| 8 | **Child waits are visible.** `WorkflowWaitClosure.Enumerate` walks a definition and its pinned child definitions (`core.workflow-call` and resolvable `core.workflow-interface-call`, bounded by `WorkflowCallLimits.MaximumDepth`, cycles skipped) and returns each Wait with its path, duration and execution bound (call-node bound times the child's own bound). `WorkflowWaitOptions.ContainsWait`, which feeds the waiting-run cap (`LocalWorkflowRuntime` and `ControlledRun.HoldsWaitCapacity`) and the runner's fail-closed capability check, uses it, and `WorkflowWaitOptions.Check` charges and bound-checks child waits through it. The validator's `wait.placement` rejection of a child Wait is unchanged. | Prerequisite 2: the cap and the budget must not be bypassable once the rejection is lifted. |
| 8a | **The closure fails closed, defensively.** A child that cannot be inspected (a cycle by workflow id, an unresolvable interface call, a missing pinned id or definition, nesting past `WorkflowCallLimits.MaximumDepth`) is returned in `WorkflowWaitClosure.Analyze(...).Unverified` and counts as possibly containing a Wait: `ContainsWait` is true, which only affects waiting-run cap accounting. `Check` reports `wait.unverifiable` at the call path only when the definition itself contains a Wait node, so a workflow with no top-level Wait is admitted exactly as before even when a child is uninspectable (the validator already rejects child Waits). A definition with no call nodes skips the child walk (tested through an internal walk counter), so its result is identical to the earlier top-level scan. | A skipped child must never mean "no wait", and the walk must never reject a previously admitted workflow. |
| 9 | **Reconciliation is unchanged and now pinned.** Tests show several unsettled `wait.requested` events of one node and invocation stay separate by `waitId`, and a settlement resolves only its own wait in a settled/unsettled mix. | Prerequisite for concurrent waits. |

Known limits left for the slice that raises the limit: `waitingForNode` and `waitingForScope` are still single shared fields (they describe the last boundary, not each branch), and the boundary admission window (`executionSlot.WaitAsync` after the in-flight count dropped) can stall a sibling while another waits for the shared slot. Neither is reachable at limit 1.

### What remains before each placement can be enabled

Each placement needs its own review and the listed changes. Nothing below is done.

**Sequence output.** (a) Prove or document that Sequence outputs run strictly serially, or else treat them as concurrent and raise `ConcurrentWaitLimit` for them. (b) Relax the Sequence entry in `NodesInsideRegions` and add `Sequence` handling to `WorkflowWaitPlacement.ExecutionBounds` (an output reachable from a Sequence executes once per activation). (c) Pass the Sequence output scope id into `WorkflowWaitRequest` from the runner's Sequence path. (d) Add the authorization-to-outcome test for a tool node that follows a Wait. (e) Decide the viewer state for a Wait in a non-root scope (already scope-agnostic). (f) Keep the Sequence profile allowlist in step with the placement change.

**Fork/Join branch.** (a) Raise `ConcurrentWaitLimit` to the branch count (at most the Fork width) from the runner or host, and call `WaitForBranchStartAsync` for each branch start so the in-flight count is right. (b) Replace the anonymous shared execution slot with per-branch accounting, or define that all branches share one slot. (c) Define `run.paused` acknowledgement semantics for the UI while branches wait. (d) Decide whether static `Check` charges concurrent waits as a sum (safe, current meaning) or as the maximum. (e) Prove stop settles every pending wait at once. (f) Relax the Fork, Branch and Join entries in `NodesInsideRegions` and the fail-closed no-edge-table branch. (g) Add runner scope ids for branches. Step stepping and checkpoint recovery stay rejected.

**Sub-workflow.** (a) Remove the child `wait.placement` rejection in `WorkflowValidator.ValidateNested` only after confirming `WorkflowWaitClosure` covers every way a child is pinned. (b) Validate `request.NodeId` in `ControlledRun.WaitAsync` against the child definition: it currently looks the node up in `header.Definition` only, so a child Wait id would fail the cross-check. (c) Pass the child scope id and invocation through the call. (d) Test the 32-run cap and `HoldsWaitCapacity` with a child Wait. (e) Extend the viewer and reconciliation node lookup (`Definition.Nodes.ContainsKey`) to child node ids. (f) Decide how the child's loop bounds multiply into the parent's budget (the closure already multiplies them).

### Verification

Core `WaitNodeTests` and `ReconciliationEvidenceTests`; AgentFramework `WaitPerWaitStateTests` (limit 1 behavior, limit 2 per-wait state and scope evidence, atomic budget, cancel, dispose, and both pause-acknowledgement cases with `ManualTimeProvider` and no sleeps). The limit-2 cases drive the gate directly because no graph can produce concurrent waits yet; no real concurrent graph run is verified.

## Sequence output Wait facts (2026-11-25)

Fact-finding for prerequisite 4 of "Wait placement review outcome (2026-11-25)" (Wait in a Sequence output). **No placement rule
changed and no behavior was relaxed:** the validator still rejects a Wait in a Sequence output (`wait.placement`), and the unified
Sequence path profile independently rejects it (`sequence.path.node`). Every fact below is pinned by a test in AgentFramework
`SequenceOutputWaitFactsTests`, which drives the production runner, dispatcher, admission owner, Sequence coordinator, and the host
`ControlledRun` gate with `ManualTimeProvider`. The only test-only piece is the internal runner entry
`ExecuteIgnoringWaitPlacementProofAsync`, which ignores exactly the `wait.placement` and `sequence.path.*` validation issues (every
other issue still throws) and is not reachable from persisted content or any host.

### Decision table

| # | Question | Observed behavior (test) | Verdict for relaxing |
| --- | --- | --- | --- |
| 1 | Do outputs run concurrently or one at a time? | **Concurrently.** The production root path (no dispatch session) calls `DispatchNext` for every output in one loop, then `Task.WhenAll`s the sends; no `maximumConcurrentOutputs` applies there (that cap, 1 to 4, exists only for sessions nested in a Loop or For Each pass). `sequenceEventGate` only serializes lifecycle-event delivery, not execution. With the first output's tool held, the second output's tool started and completed (`Production_dispatches_every_output_at_once_...`). Execution advances in lockstep Agent Framework supersteps: the second output's later nodes (Output, collector) and its `sequence.output.completed` come only after the held node of the first output ends (`A_wait_stalls_the_sibling_output_...`). Drain mode (`DrainInFlightOutputs = true` in production) is therefore real concurrency, not an ordering. | **Unfavorable.** Prerequisite 4(a) resolves to "treat as concurrent": two waits in two outputs fail the run today (`A wait is already pending.`, first wait settled `wait.interrupted`, `Two_waits_in_two_outputs_collide_...`). `ConcurrentWaitLimit` must be raised for this placement and the static budget charged as a sum (already the case). With limit 2 both waits run, each with its own `waitId` (`With_a_limit_of_two_...`). |
| 2 | Scope and lineage on a Wait in an output | `RecordWait` carries `ScopeId` and `LoopIteration` from the request, but the runner sets them only when `received.ActivationFrame` is non-null. A production root Sequence output has no frame, so `wait.requested` and its settlement have **no `ScopeId`, no `loopIteration`, and no `sequenceLineage`** in the payload. The wait's `execution.activated` event does carry `sequenceLineage` (`OutputId`, `Ordinal`) and shares the wait's `InvocationId`, so attribution works only by joining on invocation id (`Wait_events_in_a_sequence_output_carry_no_scope_...`). `SequenceEvidence.TryReconstructPlayback` filters to lifecycle kinds, so `wait.*` events between `sequence.output.dispatched` and the terminal do **not** break the state machine; it returns running while pending and completed afterwards. Reconciliation shows no unresolved work after settlement. | **Needs change, not blocking.** Add Sequence output scope (`sequence/<outputId>`, the same string the collector uses) and lineage to `WorkflowWaitRequest` and the wait payloads, plus a test; the viewer already keys on the latest wait event of a node. |
| 3 | Stop, pause, cancel, drain, abandon with a pending Wait | **Stop** settles the wait as `wait.cancelled` once, each output as `sequence.output.cancelled` once, `sequence.cancelled` once, run `cancelled`, no unresolved work (`Stop_during_an_output_wait_...`). Note the sibling whose tool already completed is also recorded cancelled, because its collector step never ran (superstep stall, row 1). **Pause** is acknowledged at the wait, the clock keeps running, the node holds after elapse, and Resume completes (`Pause_is_acknowledged_at_the_wait_...`). **Defect:** with a sibling output's tool still executing, `run.paused` is recorded anyway (`Known_gap_pause_is_acknowledged_...`): runner boundaries keep the in-flight count at one for the whole Sequence, so the wait's request drops it to zero, and `WaitForBranchStartAsync` is not called for outputs. Without a Wait the same scenario does **not** acknowledge the pause (`Pause_without_any_wait_is_not_acknowledged_while_a_sibling_output_tool_is_executing`): Agent Framework supersteps run in lockstep, so no boundary is reached until the held tool returns. The gap exists only because of the Wait. **Sibling failure** (a tool throws) settles the pending wait as `wait.interrupted` with the reason "The host stopped while the wait was pending", not `wait.cancelled`, because the host never requested a stop (`A_failing_sibling_output_settles_...`). **Failure termination in a sibling** is invisible while the wait runs: the failed output is settled by the collector after the superstep, so drain does not act and the abandon grace never starts even when shorter than the wait; the waiting output then runs to completion and the Sequence ends failed (`A_failure_termination_in_a_sibling_output_is_invisible_...`). A wait can delay failure visibility by up to the per-wait maximum; Stop is prompt. | **Unfavorable until fixed.** (i) Per-output in-flight accounting so pause is not acknowledged while a sibling executes. (ii) Decide the settlement kind and reason for a failure-driven cancellation of a pending wait (cancelled with an accurate reason, or keep interrupted and fix the text). (iii) Decide whether a pending wait should be preempted when a sibling terminates the run. |
| 4 | Wait between tool authorization and outcome | **Unreachable.** `approval.target` ("an approval must immediately precede exactly one MCP tool node") rejects a Wait between an Approval and its tool, independent of placement, and the test seam does not ignore it (`A_wait_between_an_approval_...`). A Wait **before** an Approval runs and completes before `approval.requested`; no `wait.*` event falls between `approval.approved` and the tool's completion (`A_wait_before_an_approval_...`). An Approval in a Sequence output also needs the approval-to-tool data edge, or `ControlledRun` rejects the action as not matching the captured workflow (also true without a Wait). | **Favorable.** No change needed. |

### Recommendation: defer

Do not relax the Sequence output placement yet. Blockers, in order:

1. Raise and test `ConcurrentWaitLimit` for outputs (rows 1 and 3), and keep the static budget as a sum.
2. Carry the Sequence output scope and lineage on `WorkflowWaitRequest` and the wait events, with production tests (row 2).
3. Fix per-output in-flight accounting for pause acknowledgement (row 3, defect).
4. Decide the settlement kind and reason when a sibling failure cancels a pending wait, and whether a wait should be preempted by a terminating sibling (row 3).
5. When all of those land: relax the Sequence entry in `NodesInsideRegions`, add `core.wait` to the unified Sequence path allowlists (`supportedPathNodes` and the linear-path check in `ValidateUnifiedSequenceGraph`), and move the characterization tests above onto the validated production entry point.

Row 4 and the playback state machine need no change. Not verified: Studio authoring, a Wait inside a Sequence that is itself nested in a Loop or For Each (still rejected), Waits in non-unified Sequence schemas, and a real browser.

### Sequence output pause acknowledgement design note (2026-11-25)

**Finding.** The defect needs a Wait. With two concurrent outputs, one tool held and no Wait, `RequestPause` stays unacknowledged until the held tool returns, because the next runner boundary is not reached before the superstep ends. A Wait in one output calls the register path in `ControlledRun`, which decrements the single in-flight count (held at one for the whole Sequence by the Sequence's own boundary) to zero and acknowledges the pause while the sibling's tool still runs. The Wait placement remains rejected by the validator, so no shipped workflow can hit this.

**Intended semantics.** A pause is acknowledged only when no node is executing; nodes already running may finish; a pending Wait or approval does not count as executing.

**Why no production change.** Satisfying that needs the host to know how many nodes the Sequence's concurrent outputs are executing, i.e. per-node (or per-output) in-flight tracking with the runner reporting each node start and end. Today the count is one number driven by serial boundaries, and Wait and approval registration assume they are the only running node. That is a redesign of the gate, so production is unchanged and the behavior stays pinned: `Known_gap_pause_is_acknowledged_at_the_wait_...` characterizes today, and the skipped `A_pause_is_not_acknowledged_at_a_wait_while_a_sibling_output_tool_is_executing` states the desired result. This remains blocker 3 above.

## Per-activation in-flight tracking: attempted and held back (2026-11-25)

A hybrid design for `ControlledRun` was implemented in an isolated copy and reviewed adversarially; it is **not merged**. It kept the baton count, added a set of executing (node id, invocation id) activations fed from node lifecycle events, and switched a run permanently to set-based quiescence when a Wait or approval registered while a sibling was executing. The skipped test `A_pause_is_not_acknowledged_at_a_wait_while_a_sibling_output_tool_is_executing` stays skipped.

The review found two blocking problems:

1. **The switch is order-dependent.** It happens only if the sibling has already emitted `node.started` when the Wait or approval registers. Sequence outputs run concurrently, so if the waiting lane registers first the run falls back to the old baton logic and the early pause acknowledgement returns. The new tests did not control which lane registered first.
2. **The shared execution slot stays held across an unbounded approval** in tracked mode when a sibling settles and no pause is pending, because nothing re-checks quiescence on removal. That starves other runs for as long as a human takes to decide.

Non-blocking findings: the changed `Step` handling applied to untracked sequential runs too, so a leaked set entry for the stepped node id would stop `pauseAfterSteppedNode` from ever firing; the approval reacquire path re-adds no key; `TracksActivation` tracked unknown node ids against its own description; a 4096-entry cap silently stops tracking; and a leaked entry in the permanent tracked mode would hang pause forever, which the baton design could not do.

**Direction chosen.** Do not ship a sticky mode switch. The only reachable trigger today is an Approval in a Sequence output, because a Wait is rejected by validation there. The simpler design to evaluate first is to reject an approval or Wait beside concurrently running Sequence outputs at validation, which removes the set and its leak surface. If concurrent waits are later required, a replacement must enter tracked mode from the boundary path rather than at registration, release the slot when the set empties while a suspension is pending, and prove every started node ends with a terminal event.

## Approval beside concurrent Sequence outputs: attempted and rejected (2026-11-25)

An approval inside a Sequence output can acknowledge a pause while a sibling output is still executing. A fix was tried in an isolated copy: the approval skipped the in-flight decrement and the slot release, marked by a non-journaled flag set from the Sequence lineage. It was **not merged**. Adversarial review found two blocking problems:

1. **Host-wide, unbounded starvation.** The execution slot is one semaphore shared by every owned run, and a pending Sequence-output approval holds it until a human decides or the run is stopped. Waits are capped so they cannot starve other work, and the same cap logic would be needed here.
2. **The invariant still leaks.** The in-flight count is pooled across outputs, so the reacquire on a decision made while the sibling still runs drops the count to zero, and a multi-node sibling's next gated node acknowledges the pause. The invariant the fix claimed does not hold.

The simpler design the review recommends is to reject an approval inside a Sequence output at validation, mirroring `wait.placement`. That is a compatibility-breaking change for saved workflows of that shape and needs an explicit decision and a migration path, so it is not made here. The real fix is per-output in-flight accounting, which remains deferred. The early `run.paused` defect stays open and documented, with its skipped desired-behaviour test.

## Approval placement rule (2026-11-25)

**Rule.** `WorkflowValidator` rejects an Approval whose execution path lies inside a Sequence output of a Sequence with more than one output. The issue is `approval.placement` at `nodes.<approval>`. The walk is the region walk behind `wait.placement`: `WorkflowWaitPlacement.NodesInsideRegions` and the new `NodesInsideConcurrentSequenceOutputs` share `NodesReachableFromOpeners`, and only the opening Sequence outputs and the reported node type differ. Approvals on the root path, after a Fork/Join region, or in a Loop or For Each body are not reported by this rule.

**Why.** Outputs of one Sequence run concurrently (row 1 of "Sequence output Wait facts"). An approval suspends its own output while the siblings keep executing, and the in-flight count is pooled across outputs. The "attempted and rejected" section names rejection at validation as the simpler design. Waits keep `wait.placement`; their rule is unchanged.

**What still works.** Approvals on the root path and after a Fork/Join region validate. The approval-to-MCP-tool target rule (`approval.target`) is unchanged.

**Facts found while implementing.**
- The unified Sequence path profile already rejected an approval in a Sequence output as `sequence.path.node` and `sequence.path.terminal`, so no validated graph contained one. The new diagnostic is specific and independent of the path profile, as `wait.placement` is. It adds no new rejection of a validated saved workflow.
- Sequence outputs need 2 to 4 entries (`SequenceOutputLimits.MinimumOutputs`), so a one-output Sequence never validates (`sequence.configuration`). The "single-output Sequence keeps working" clause has no validated case. The test pins only that the placement rule does not fire for a one-output Sequence.
- A Sequence graph has exactly one Output barrier (`sequence.count`), so no root-path step can follow a Sequence in the same graph. "After a join" is therefore tested as an approval after a Fork/Join region.

**Migration for saved workflows.** Nothing validated changes, because the path profile already rejected this shape. An author whose workflow fails with `approval.placement` or `sequence.path.node` has two options. Split the Sequence so the gated tool runs on a single path, with the approval and tool on a root path before the Sequence, when the tool input is available there. Or move the approval onto a path that is not a Sequence output.

**Test seam.** `WorkflowRunner.ExecuteIgnoringWaitPlacementProofAsync` also ignores `approval.placement`, as it already ignores `wait.placement` and `sequence.path.*`. It stays internal and test-only. The two approval-driven characterization tests in AgentFramework `SequenceOutputWaitFactsTests` are bypass-only: they assert the production rejection and then run through the seam. The `approval.target` hazard still throws through the seam.

**Not verified.** Studio authoring feedback for this diagnostic, and browser behavior. Core unit tests cover the validator and walk; no runtime change was made.

## Sub-workflow Wait (2026-11-30)

Implements the "Sub-workflow" checklist of "What remains before each placement can be enabled": `core.wait` may sit on a legal path of a
pinned child of a `core.workflow-call` or `core.workflow-interface-call`, at any depth up to `WorkflowCallLimits.MaximumDepth`. Fork/Join
branch and Sequence output placement stay rejected, inside a child as well as in the caller. The single-slot semantics are unchanged:
`ControlledRun.ConcurrentWaitLimit` is still 1, and no code path raises it. This section lists what each checklist item found in the code,
the decisions made, and what still needs review. It does not change the 2026-11-25 ruling.

### Checklist, verified against the code

| # | Item | Finding | Change |
| --- | --- | --- | --- |
| 1 | Remove the child rejection in `WorkflowValidator.ValidateNested`. | `ValidateNested` also runs `ValidateDefinition` on every child, and that already applies the full placement walk to the child's own nodes (path prefixed `...workflowCall.definition.`). The extra loop was only the blanket rejection. | The blanket loop is deleted. A Wait in a child Sequence output or Fork branch is still `wait.placement` at its child path, and every other Wait rule (`wait.schema`, `wait.duration`) still applies in a child. Tests pin each. |
| 1a | Not on the checklist: **the caller's regions.** | A child Wait is safe only if the call is on a sequential path. A call node in a parent Fork branch or Sequence output would let two waits (or one wait plus a sibling) run at once against a limit of 1, which throws mid-run. The child's own placement check cannot see this. | New validator rule: a call node whose pinned child contains a Wait at any depth, and that sits in a Sequence output or Fork/Join branch, is `wait.placement` at `nodes.<callId>`. It uses the same region walk and the same fail-closed no-edge-table branch as a Wait. A call in a Loop or For Each body is allowed, as for a Wait. |
| 2 | Check `WorkflowWaitClosure` against every way a child can be pinned. | A child is pinned only by `WorkflowCall.Definition` or by `WorkflowInterfaceCall` through `WorkflowInterfaceResolver.ResolveOperation`; the validator, closure, runner and `WorkflowRunDependencyClosure` use the same two. The closure already walked both, bounded by depth, with cycle detection by workflow ID. | The two resolution sites in the closure were folded into one `TryResolveChild` so the closure, the region rule, and the host path check cannot disagree. `Check` now reports `wait.unverifiable` whenever the workflow has **any** wait found (top-level or in a verified child), not only a top-level one, because a skipped child may hide more waits. A workflow with no wait anywhere is admitted exactly as before. |
| 3 | `ControlledRun.WaitAsync` validates against the child definition. | It looked the node up in `header.Definition` only, so a child Wait ID was rejected as "does not match", and, were it ever to match a root node ID, a request could borrow the root node's duration. | `WorkflowWaitRequest` gains `WorkflowPath` (the existing `WorkflowApprovalScope` list the runner already keeps for approvals). `WorkflowWaitClosure.TryResolveCallPath` walks it from the captured root, requires each step to be a call node pinned to exactly the named revision ID and content hash, re-hashes the embedded definition (`WorkflowJson.MatchesHash`), and enforces the depth limit. The host looks the node up in that owner definition and re-derives the duration there. A request with a call invocation but no path, or whose evidence scope does not name the path's call nodes in order, is refused. A child node ID without its path is refused. |
| 4 | Pass the child scope and invocation through the call. | `ExecuteWorkflowCall` created the child runner with only a clock, and the host writes wait events directly to the journal (they do not pass through the parent's recorder that prefixes child events). | The child runner gets two internal init properties: the full evidence scope of its call (composed exactly as the parent's recorder prefixes the child's own events, so a wait's scope equals the scope of the same node's `node.started`), and the call node's invocation. The request carries the scope (`ScopeId`, adding the child loop frame when the Wait is in a child Loop body) and `CallInvocationId`; the payload gains a trailing `callInvocationId`, omitted at top level, so a top-level payload is byte-identical. |
| 5 | `ContainsWait` recurses so the cap and `HoldsWaitCapacity` see child waits. | Already done in "Wait per-wait state" (sub-decision 8) as groundwork; both `LocalWorkflowRuntime` and `ControlledRun.HoldsWaitCapacity` call it, as does the runner's fail-closed gate check. | No code change. It was unreachable while the validator rejected child waits; it is now exercised end to end (cap of 1 refuses a second run whose only wait is in a child, and a top-level wait run and a child wait run share the cap). |
| 6 | Reconciliation and viewer node lookup. | `WorkflowWorkEvidence` already resolves each event's `ScopeId` to the pinned child definition through `subworkflow.evidence` (commit 44f9a12c), so a child `wait.requested` is checked against the child's nodes, correlated by `waitId`, and needs no new enum value. The viewer's `WaitPlayback` only treats root Wait nodes, but child nodes are not drawn; the call node already showed the latest child event, which for a wait was the raw kind `wait.requested`. | Reconciliation: no code change, pinned by a restart test. Viewer: the call node shows "Child waiting <duration> ... recorded deadline ... (display only)" and "Child wait elapsed/cancelled/interrupted by host shutdown", from the event alone. The reconciliation item still carries no node ID for child work (its public shape has no scope), as for every child work item. |
| 7 | Multiply the child's loop bounds into the parent budget. | Done in sub-decision 8: `Walk` multiplies the call node's own bound by the child Wait's bound. | No code change; pinned (parent Loop of 4 around a child Loop of 3 charges 12 executions, a For Each parent charges 64, and a budget one second short is rejected `wait.budget`). A runtime test runs the parent-loop case within a 2-minute budget and refuses the 3-iteration variant at admission. |

### Decisions made

| # | Decision | Why |
| --- | --- | --- |
| 1 | **A call that reaches a Wait follows the Wait region rule** (rejected in a Sequence output or Fork/Join branch, at any call depth). The alternative, allowing it and raising `ConcurrentWaitLimit`, was not taken. | The checklist did not cover this, and the concurrency work (per-branch slot accounting, pause acknowledgement, budget under concurrency) is still deferred. It is the most conservative option: nothing a user could already build changes, because a child Wait could not exist before. **Needs review** if Fork-branch waits are later enabled; the two rules should be lifted together. |
| 2 | **Reuse `WorkflowApprovalScope` as the wait call path.** | The runner already maintains it per child, with the revision and hash an approval verifies. One identity format, one verification shape. |
| 3 | **Attribution is by exact pin plus an ordered scope check**, not by trusting the runner's node ID. The scope check (`WorkflowWaitScope.NamesCalls`, tightened after review, see below) requires the path's call node IDs contiguous and in order, with only loop/For Each frame pairs (`name/number`) before, between and after them. | A forged request cannot name a child the run did not capture. The check accepts a parent loop scope (`loop/2/call`) and a child loop frame (`call/loop/1`) but refuses stray segments. Exact equality is not used because the frame names are composed by the runner from loop IDs inside the child, which the host does not re-derive. |
| 4 | **Additive public surface only:** two optional properties on `WorkflowWaitRequest`, and the public `WorkflowWaitClosure.TryResolveCallPath` and `WorkflowWaitPlacement.WaitingCallsInsideRegions`. Existing constructors and positional arguments are unchanged. | Compatibility: no schema or wire change, no new event kind, no version gate. An older reader ignores the added payload property. |
| 5 | **Sequence and For Each runner internals untouched.** The structured-proof child runner (`ExecuteProofWorkflowCall`) is not given a scope prefix. | By instruction. It should fail closed (not tested): a child Wait run through that path would carry a call path but a scope that does not name the call, and the host's scope check would refuse it. The validator already keeps a call that reaches a Wait out of every Sequence output. |

### Limits and things not verified

- Runtime execution of a **WorkflowInterfaceCall** child that waits is not exercised; only its validation, closure, region rule, and call-path resolution are (Core). The existing interface-call execution tests use schema 1.19 children, which cannot hold a Wait. Resolution uses the same `ResolveOperation` the runner uses, so a mismatch would fail closed at the host path check.
- Reconciliation of an unsettled wait in a **child loop** body at restart is not tested (the settled case is). The scope walk uses prefixes, so it should resolve, but that is reasoning, not evidence.
- A child's own Fork/Join and Sequence regions stay out of scope, as does any wait behind them.
- Approvals inside a waiting child, pause with a breakpoint set on a child node ID that also exists at the root, and Studio authoring of a call to a waiting child in a real browser are not verified.
- No Studio or editor message was changed except the palette hint; the caller-region rule reports `wait.placement` at the call node, which Studio shows as a validation issue on that node (not checked in a browser).

### Verification

Core `SubWorkflowWaitTests` and the updated `WaitNodeTests`; AgentFramework `SubWorkflowWaitExecutionTests` (production runner, child
runner and `ControlledRun`: elapse, nested scope and `callInvocationId`, child loop scope and iteration, parent-loop bound, pause/resume,
cancel (running and paused), clean shutdown, per-wait and budget bounds at admission and at the runtime backstop, the cap with a child wait,
host path validation, restart and reconcile, checkpoint and stepping refusal, runner fail-closed); Hosting `WaitViewerTests` (child wait on the
call node). No test sleeps for a wait: `ManualTimeProvider` drives the clock.

### Review outcome (2026-11-30)

The three-role review ran on 2026-11-30 (proponent, opponent, adjudicator). Outcome: the design is **accepted, subject to the fixes below**, all of which are now implemented with regression tests that failed before the fix.

| # | Defect found | Fix | Test |
| --- | --- | --- | --- |
| 1 | The host scope check accepted any in-order subsequence of the call IDs, and `CallInvocationId` was never validated. | A request with a call path must carry a `CallInvocationId`, and one without a path must not. The scope must be the call node IDs contiguous in order with only frame pairs around them (`WorkflowWaitScope.NamesCalls`). Exact equality was not feasible: the child's loop frame names are runner-internal. | `SubWorkflowWaitTests` scope theories (Core); `SubWorkflowWaitExecutionTests` forged scopes and invocation rules. |
| 2 | The viewer's `WaitPlayback(id)` matched events by node ID in every scope, so a root Wait and a child Wait with the same ID shared state. | Root nodes match only events whose scope names no call (`WorkflowWaitScope.IsRootScope`: absent, or frame pairs only). A child's events render on its call node as before. | `WaitViewerTests` colliding ids. |
| 3 | `ControlledRun` cleared `skipBreakpointOnce` at the end of `WaitAsync` by node ID only. | Cleared only when node ID and boundary scope both match, as at the boundary check. | `A_child_wait_does_not_consume_the_breakpoint_skip_of_a_root_node_with_the_same_id`. |
| 5 | `WorkflowWaitOptions.Check` used `checked` arithmetic and could throw `OverflowException` on a huge duration or nested multipliers. | The per-wait charge, the running total and the closure's multiplier saturate. Overflow reports `wait.bound` and/or `wait.budget` instead. | `A_huge_duration_under_nested_multipliers...`, `Two_huge_waits_saturate...`. |

Known limits recorded, not fixed:

- **Rollback (6).** An older validator rejects a revision that contains a child Wait with `wait.placement`, so a host rollback strands those revisions (they cannot be reopened as valid there). An older viewer shows a child wait event through its generic scoped-event handling on the call node (the raw event kind), not the child-wait text.
- **Hashing under the lock (4).** `TryResolveCallPath` re-hashes each embedded child definition while `WaitAsync` holds the run's gate lock, once per wait. Acceptable at a waiting-run cap of 1 and shallow depth; cache the verified hash per run later.
- **Unresolvable interface call (7).** `ValidateNested` skips an interface call it cannot resolve for the Wait rules. The unresolvable call itself is reported as `workflowInterfaceCall.configuration` at `nodes.<id>.workflowInterfaceCall` by `ValidateDefinition` (verified in the validator source), and `WorkflowWaitOptions.Check` independently reports `wait.unverifiable` for any call whose child cannot be inspected when the workflow has a wait. The wait placement rules therefore are not the control that catches it.

## Wait in Sequence outputs and Fork branches: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of a draft that would allow `core.wait` in Sequence outputs and Fork branches with dispatcher-driven "lane batons" (`AddLanes` at fan-out, `LeaveLane` when a lane ends), definition-derived `ConcurrentWaitLimit`, and lane payload fields.

**Outcome: lane batons rejected; Sequence outputs that can reach a Wait run one at a time; Fork-branch Waits stay rejected.**

- Verified: top-level Sequence outputs dispatch concurrently (`WorkflowRunner.Sequence.cs` root loop, then `Task.WhenAll`); only the dispatch-session path caps concurrency. The in-flight count has no node-end hook; it falls only at the next boundary or at Wait/approval registration. A sibling whose node finished cannot reach its next boundary while another lane's Wait holds the superstep, so a baton would keep the run counted for the whole wait: pause stays unacknowledged and the per-runtime execution slot (`SemaphoreSlim(1,1)`) stays held, starving every run on the host. Lane exits that bypass the gate (internal termination handoff, `activation.aborted`) would leak batons and hang pause.
- Verified: `SequenceProductionDispatchSession` with `maximumConcurrentOutputs: 1` admits the next output only from the source's `completed` handler, which the collector sends when an output finishes. At the root it needs a frame-less, Break-disabled session variant, because putting an activation frame on root messages would change boundary scopes and the Wait's `ScopeId`, which `TryFindWait` relies on being null for root Waits.
- `scopeAtRequest` reading the shared `waitingForScope` is not a present defect: placement keeps Waits and waiting calls out of concurrent regions. Taking the scope from `request.ScopeId` instead would be wrong inside a child (the request scope carries the wait-scope prefix; skip-once is keyed on the unprefixed boundary scope). If concurrency ever arrives, capture the boundary scope per invocation.
- Increments, each failing-first: (1) a shared Core predicate naming Sequences whose outputs can reach a Wait; (2) a frame-less root dispatch session with limit 1 when it holds: output 2 starts after `wait.elapsed`, pause is acknowledged at the wait with nothing executing (rewriting the known-gap tests), stop settles once, `ConcurrentWaitLimit` stays 1, and a Sequence without a Wait still dispatches every output at once; (3) lift `wait.placement` only for Waits on linear Sequence output paths, with a validator note that the outputs run sequentially, keeping Fork branches, nested regions, regions in loop bodies or child calls, and waiting calls in regions rejected; (4) a Studio "runs sequentially" state and docs.
- Not needed under serial outputs: lane payload fields, an `IWorkflowLaneGate`, sibling-failure preemption, a raised concurrency cap. Budget stays the static sum, which is exact when outputs run serially. Approval placement is unchanged.
- Parity: sequential outputs differ from Unreal, where `Then 1` fires as soon as `Then 0` reaches a Delay; docs must say so. The route to Delay parity for both Sequence and Fork is a latent Wait that yields its superstep and resumes on a timer message, so no sibling stalls in lockstep and no slot is held. That needs its own design note and three-role review before any spike.

## Latent Wait review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of a design note: a Wait that ends its handler and resumes through a Microsoft Agent Framework `RequestPort` (`waitId` as the `RequestId`), with a host timer supplying the response and the runner driving its own loop with `WatchStreamAsync(blockOnPendingRequest: false)`.

**Outcome: run a pure Agent Framework spike first; land the serial Sequence-output increment in full; do not call the result Delay parity.**

- Verified in the 1.26.0 package (decompiled): `AddExternalResponseAsync` only queues a delivery; the request leaves the pending set inside the next `AdvanceAsync`; the run loop exits on no unprocessed messages and then computes `PendingRequests` or `Idle`. So a response sent between loop exit and the status line yields a `PendingRequests` halt followed immediately by another superstep: such a halt does not prove the run is quiescent. An unknown, duplicate or wrong-port response throws inside `AdvanceAsync` and faults the run asynchronously. `RequestInfoExecutor` forwards both the `ExternalResponse` and the raw data unless the request is wrapped; edge conditions receive `null` for messages of another type, and a direct edge drops a type mismatch unless the target has a catch-all handler.
- Spike (pure Agent Framework test, no VAW runtime code), go/no-go: (a) a multi-superstep sibling chain finishes before the response is sent; (b) a response sent during a sibling superstep gives exactly one continuation and no raw duplicate, and the type-mismatch drop holds; (c) the halt race: decide between "the host sends only after a halt, timers just signal the runner" (preferred) and "mid-run sends tracked by a sent-but-unconsumed count that must be zero for a halt to count as quiescent"; (d) a duplicate or unknown id faults the run, which is why the host claims each response atomically under the gate lock, with stop, Break and frame cancel claiming first; (e) a send after `CancelRunAsync` neither hangs nor raises an unobserved error. Also pin the package internals with tests and keep checkpoints refusing Wait.
- Accepted direction if the spike passes: one mechanism rolled out in stages (Sequence outputs, then linear paths after byte-identical regressions, then Fork); parked state split between serializable request data and a runner table keyed by `waitId`; a definition-derived `ConcurrentWaitLimit` with a host cap; `wait.cancelled` with an additive reason when a sibling ends the run; durable Wait checkpointing as a separate decision with a wall-clock authority; the continuation as a separate executor behind a conditional, null-rejecting edge. Slot release only at a halt proven quiescent by the choice in (c).
- Naming: supersteps are barriers, so a 1 s Wait beside a 5-minute agent call still resumes after the call. The feature is a non-blocking Wait ("sibling progress during a Wait"), not Delay parity.
- Serial increment: land all of it (predicate, frame-less root session, placement lift, Studio state), with the Core predicate as the single source for both placement and the Studio state, and wording that describes current behaviour ("outputs currently run one at a time") rather than a permanent contract.
- Next: land the serial increment; time-box the spike; record its result and the (c) choice here; run a fresh review of the production design (run-loop rewrite, tickets across halts, quiescence checks only after the final idle halt, Break settling parked Waits, evidence order, the null-rejecting edge audit); then implement for Sequence outputs first.

## Sequence output Wait: implementation (2026-12-03)

Implements the four increments of the 2026-12-03 review outcome above. Each was written test-first and seen failing before the fix. This is
**current behaviour, not a permanent contract**: a later non-blocking (latent) Wait may let outputs start sooner, and the single Core
predicate below is the one place to narrow when that happens.

| # | Increment | What changed | Tests |
| --- | --- | --- | --- |
| 1 | Shared predicate | `WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition)` names every Sequence whose outputs execution-reach a Wait, or a call whose pinned child contains a Wait at any depth, also through nested regions. `RunsOutputsOneAtATime(definition, sequenceId)` wraps it. Without an edge table every Sequence is named when a Wait exists (fail closed toward one at a time). The runner, the validator lift, the validator note and Studio all read this predicate and nothing else. | Core `SequenceOutputWaitPlacementTests` (Wait in one output, no Wait, Wait before the Sequence, nested Fork region, no edge table). |
| 2 | Runtime | `BuildSequenceProductionWorkflow` gives the Sequence source a `SequenceProductionDispatchSession.OneAtATimeAtRoot(coordinator)` when there is no caller session, no pass scope, and the predicate holds. The session has no activation frame (root messages stay frame-less, so boundary scopes and the root Wait's null `ScopeId` are unchanged), an empty Break set, and `maximumConcurrentOutputs: 1`; the next output is admitted from the collector's `completed` message. It also passes the `sequence:<outputId>` dispatch boundary for every later output, as the concurrent root path does; nested sessions are unchanged. Break wiring and the edge table still see no session. `ConcurrentWaitLimit` stays 1. A Sequence without a Wait keeps dispatching every output at once. | AgentFramework `SequenceOutputWaitFactsTests`: second output dispatched and started only after `wait.elapsed`; pause acknowledged at the wait with nothing executing (replaces `Known_gap_...`); the formerly skipped desired-behaviour test is now an active test (pause not acknowledged while an earlier output's tool runs); stop settles the wait once, first output cancelled, second skipped; two waits in two outputs run one after the other at the default limit 1; earlier-output failure skips the later output; later-output failure and termination come only after the wait elapsed; per-output dispatch boundaries; no-Wait production dispatch unchanged. |
| 3 | Placement | `NodesInsideRegions` no longer reports a Wait that only Sequences named by the predicate reach, when each such Sequence is itself on a sequential path (not reachable from any Sequence or Fork opener or loop body) and holds no Sequence, Fork, Branch, Join, Rendezvous, Loop, For Each, Loop body or Break on its output paths, and no Fork branch or loop body reaches the Wait. `core.wait` joins both unified Sequence path allowlists. `ValidateNested` re-rejects such a Wait inside a child workflow (`wait.placement` at the child path). Calls that reach a Wait stay rejected in every region, and Approval placement is unchanged. | Core accept/reject matrix in `SequenceOutputWaitPlacementTests`, updated `WaitNodeTests`, existing `SubWorkflowWaitTests` child rejection. |
| 3a | Validator note | `ValidationIssue` has no severity, and every issue from `Validate` blocks save-to-publish, publish and run in Studio. The least invasive consistent option is a separate `WorkflowValidator.Notes(definition)` that reuses the `ValidationIssue` shape and is never part of `Validate`. Its only note is `sequence.outputs.sequential` at `nodes.<sequenceId>`, from the predicate. No existing contract changes. | `A_wait_on_a_linear_sequence_output_path_gets_a_non_blocking_note_on_the_sequence`. |
| 4 | Studio | New `SequenceOutputsNote` component shows **Outputs currently run one at a time** on the Sequence node in the editor and the run viewer, and a longer explanation in the editor and viewer inspectors (the editor inspector replaces the "without waiting for earlier paths" text). The Wait inspector and palette hint name the new legal placement. | Hosting `SequenceOneAtATimeRenderingTests` (editor and viewer, with and without a Wait). |

**Unreal difference.** In Unreal Engine a Sequence fires `Then 1` as soon as `Then 0` reaches a Delay. Here, when an output contains a Wait,
output 2 starts only after output 1 has finished, Wait included. The user guide and run-control docs say so.

**Not verified.** A real browser (component render tests only); Sequences on the older WorkflowCall Sequence contracts, which still reject a
Wait; a Sequence containing a WorkflowCall with a Wait-bearing sibling output; a Wait on a Condition (string) arm (only the Boolean Branch arm
is run-tested). The branch-arm Wait and restart reconciliation of an unsettled Sequence-output Wait are now covered below.

### Sequence output Wait: branch and reconciliation coverage (2026-12-03)

Run-level tests in [`SequenceOutputWaitBranchTests`](../../tests/VisualAgentWorkflow.AgentFramework.Tests/SequenceOutputWaitBranchTests.cs)
(a partial of `SequenceOutputWaitFactsTests`, sharing its host and journal helpers; validated production entry
`ExecuteControlledWithParametersAndOutcomeAsync`). Graph: Sequence output `first` is a Boolean Branch whose true arm is `Wait -> tool -> Merge`
and whose false arm is `tool -> Merge`; output `second` is a plain tool.

- **Taken arm.** The Wait registers after `branch.selected` with a null `ScopeId`, no `sequenceLineage` on the wait event (the lineage is on the
  node's own `execution.activated`, joined by invocation id), and the static budget equals the requested milliseconds. The arm's tool starts only
  after `wait.elapsed`, and output `second` is dispatched only after output `first` completes. Playback reconstructs `completed`, the wait settles
  once, no unresolved work remains.
- **Not-taken arm.** No `wait.*` event and no Wait activation exist; the run completes without the clock advancing and `second` follows `first`
  immediately, so the one-at-a-time rule costs nothing when the Wait is on the other arm.
- **Stop and pause.** Stop during the branch Wait records one `wait.cancelled`, cancels `first`, records `second` skipped (never dispatched) and
  reconstructs `cancelled`. Pause is acknowledged at the Wait with no tool started and `second` undispatched; the clock keeps running, the
  continuation stays behind the pause boundary, and resume completes the arm and the later output.
- **Restart reconciliation.** The journal prefix of a real run (Wait pending in a Sequence output arm) is copied to a fresh file journal as a crashed
  process leaves it, and the restart sweep (`MarkUnfinishedAsInterrupted`) runs. The run becomes `interrupted` with no wait settlement, and
  `WorkflowRunReconciliation.Assess` reports `UnresolvedWork`, `CanResume == false`, with one `Node` item correlated by the wait id, the Wait node and
  its invocation id. This is the same shape as the top-level wait test in `WaitExecutionTests`, now proven for the Sequence-output arm.
- **Result.** All new tests passed on first run: no production defect was found and no code changed. The tests are not vacuous: with
  `RunsOutputsOneAtATime` forced to false (reverted), the taken-arm, not-taken-arm, stop and pause tests fail, along with the existing facts tests.

**Still not verified:** a Sequence containing a WorkflowCall with a Wait-bearing sibling output (the predicate names call-reachable Waits, but no
run test exists), and a Wait on a Condition (string) arm.

## Latent Wait spike result (2026-12-03)

Pure Agent Framework 1.26.0 spike, no VAW runtime code: [`LatentWaitMafSpikeTests`](../../tests/VisualAgentWorkflow.AgentFramework.Tests/LatentWaitMafSpikeTests.cs) (12 tests, all passing in 21 consecutive runs). Graph: `A` fans out over conditional edges to `W`, which sends a wrapped `ExternalRequest` (`RequestId` = wait id) to a `RequestPort`, and to a sibling chain `S1 -> S2 -> S3`. The port reaches the continuation `C` over a conditional, null-rejecting `ExternalResponse` edge; some tests let `C` forward to `D`. The host reads with `WatchStreamAsync(blockOnPendingRequest: false)`, one stream per halt. Tests named `Maf_limitation_*` assert framework behaviour the design must work around; `Pin_*` tests fail if a package bump changes an internal the design relies on.

**Outcome: GO for the production design review.** Each mechanism works, but the spike changes the (c) direction: the halt-only discipline is correct but slow, and the mid-run counter is only correct when the host decrements it from stream evidence.

- **(a) PASS.** With the request pending and no response sent, `S1`, `S2` and `S3` run in three successive supersteps. The stream then ends at a `PendingRequests` halt with `C` not run. A response after that halt resumes `C` in the next stream segment, ending `Idle`.
- **(b) PASS.** A response sent from another task while `S2`'s superstep is blocked is queued. The port takes it in the same superstep as `S3`, and `C` runs exactly once in the superstep after that, with no intermediate halt. A wrapped request's port forwards only the rewrapped `ExternalResponse` (the edge condition saw one response and zero other-type messages). Pinned contrasts: an unwrapped port forwards the response and the raw `LatentWaitElapsed`, and the conditional edge sees the raw copy as `null`. With a direct edge and a `C` that has no catch-all, a response sent after a halt delivers once, the raw copy is dropped as a type mismatch, and no error event appears.
- **(c) Halt race: PASS as evidence; the host can observe a halt while work runs.** The exact window between the loop's exit check and its status line has no hook. A send there behaves the same as a send after the status line and before the host reads the halt, because the halt carries a status snapshot. Delaying the host's consumer makes this deterministic. The host reads the old halt and its stream ends, yet `C` has already run, `D` is still running, and `GetStatusAsync` reports `Running`. Every run also read `PendingRequests` from `GetStatusAsync` immediately after the mid-run send, with the delivery queued; this is observed only, not asserted.
  - (c1) "Send only after a halt; timers only signal the host": **correct.** Every halt the host reads is quiescent (no handler active; sent equals consumed), including when a timer fires during a sibling superstep and the consumer is delayed. Cost: the continuation waits for the whole run to halt (`C` ran after `S3` and the `PendingRequests` halt). Resume latency therefore depends on all sibling work, not on one superstep.
  - (c2) as proposed, with `C` decrementing a sent-but-unconsumed count: **incorrect.** On the stale halt the count is already zero while `D` runs, so it reports false quiescence.
  - (c2) with the host decrementing the count when it reads `C`'s `ExecutorInvokedEvent` from the stream: **correct.** Executor events are written to the channel before the halt that follows their superstep, so a stale halt is read with the count above zero. The host watches again and reaches the true `Idle` halt with zero handlers active. `C` runs in the superstep right after the send.
  - **Choice: (c2) with stream-evidence decrement.** Timer sends, the counter increment and quiescence decisions are serialized under the gate lock; executor code never changes the count; slot release and the final settle happen only at a halt read with the count at zero. Reason: (c1) is simpler but makes a Wait's resume depend on unrelated sibling work, so a 1 s Wait beside a long multi-node sibling path resumes only after that whole path. That undercuts "sibling progress during a Wait" beyond the superstep barrier already accepted. (c1) stays the fallback if the production review judges the counter too fragile. The review must also cover a count that never returns to zero (a response that never reaches the continuation) and its fault path.
- **(d) PASS.** `SendResponseAsync` does not validate. Duplicate, unknown and wrong-port responses all fault the run later, inside the next `AdvanceAsync`. The fault surfaces as one `WorkflowErrorEvent` carrying an `InvalidOperationException` ("No pending request with ID …" or "… does not match the originating port …"). The stream then ends without throwing, and status is `Ended`. Two copies of a response queued before the same `AdvanceAsync` lose the valid copy too: `C` never runs and the sibling's queued message is dropped. The host must therefore claim each response exactly once, before sending.
- **(e) PASS.** After `CancelRunAsync` (status `Ended`), an awaited send and a fire-and-forget send both return normally, with no unobserved task exception after forced GC and no continuation. A new `WatchStreamAsync` ends at once with no events. `FrameworkRunAbandonmentTests` already pins that cancel and dispose wait for a handler that ignores its token.

Surprises and constraints for the production design:

- A faulted (`Ended`) run still accepts `SendResponseAsync` silently. After `DisposeAsync`, the send throws `InvalidOperationException` ("has been ended") when awaited, so an unawaited timer send after dispose would surface as an unobserved task exception. Sends must be awaited under the gate lock and must check whether the run is still live.
- The halt status is not on the event stream. The host gets it from `GetStatusAsync` after its stream ends, and that value can already describe later work.
- Not covered: a duplicate *request* id (two waits posting the same `RequestId`); checkpoint refusal of Wait (VAW-level, unchanged).

## Production latent Wait: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of building a production non-blocking Wait after the spike passed. The proponent proposed a staged rollout (Sequence outputs, linear paths, Fork) with the host counting sent-but-unconsumed responses (a corrected "c2") behind a `LatentResumePolicy` kill-switch; the opponent argued to stop at the shipped serial Sequence-output increment.

**Outcome: stop. Do not build the production latent Wait now.**

- Verified: the runner's single `await foreach (run.WatchStreamAsync(...))` is followed by invariants that assume one stream (abandon by grace, `BreakDrainFailure`, output selection with `activationBreakOutput` precedence, `EnsureQuiescent`, the gate boundary, termination and ledger checks). A latent Wait needs a multi-segment halt loop that re-checks these per segment: a hot-path rewrite for every run. The spike pins the corrected counter's ordering dependence rather than proving it, and lists duplicate request ids, a count that never returns to zero, a Wait in a loop and child runs as not covered.
- What stays: the serial Sequence-output behaviour, with its "currently" wording, the Core predicate as the single narrowing point, the spike tests as package-internals pins, and the checkpoint refusal of Wait. The benefit of a latent Wait is small by comparison: output 2 would start during output 1's Wait and a pause would be acknowledged earlier; a 1 s Wait beside a 5-minute agent call would still resume after the call because supersteps are barriers.
- Reopen triggers: a concrete scenario where output 2 must start during output 1's Wait or where pause-acknowledgement latency matters; a run-loop refactor that segments streams for another reason (for example durable Wait); or a framework API that makes halt quiescence observable.
- If reopened: halt-then-send only (c1), Sequence outputs only, runner mode gated on a Wait existing, no child-run Waits, byte-identical regression suites for linear Waits and approvals, and spike additions for a duplicate request id, a count that never returns to zero and a Wait in a loop. The corrected counter is not a production default.
- Fork-branch Waits stay rejected.
- Next effort: finish the Sequence-in-For-Each production-path gates, then function-port shapes (builds on shipped shaped JSON), then close the Decision 0082 prerequisites for records, then events (Decision 0080).

**Studio verification of the serial note (2026-12-03).** In the real Studio, a Wait connected to a Sequence output through the canvas shows "Outputs currently run one at a time · an output contains a Wait" on the node, the longer wording in the Sequence inspector, and the same note in the run viewer; the graph validated, saved and ran to completion. A layout defect (the output label input was about 29 px wide beside the Move and Remove buttons) was fixed in `workflow.css`.

## Latent Wait: deferral design note (2026-12-05)

A further three-role review (proponent, opponent, adjudicator as separate clean-context agents) considered building a latent (non-blocking) Wait and Fork-branch Waits after the spike.

**Ruling: defer latent Wait and Fork-branch Waits; ship one small slice.** The slice is this note, three more spike tests, and a clearer `wait.placement` message (text only; codes, paths and hashes are unchanged).

### The design to use if reopened: c1, halt then send

- Timers only signal the runner. The runner sends a `RequestPort` response only after it has read a halt, never while a stream is open, so every halt it reads is quiescent (nothing running, sent equals consumed).
- Each response is claimed exactly once under the gate lock before it is sent, with stop, Break and frame cancel claiming first. The request id is unique per Wait activation (the spike now pins that two requests with one id fault the run).
- Sequence outputs only, runner mode entered only when a Wait exists, no child-run Waits, byte-identical regression suites for linear Waits and approvals. The mid-run counter (c2) is not a production default.
- The prerequisite is a **yield-and-resume primitive**: a Wait that ends its handler and resumes through a later message, with the runner driving a multi-segment halt loop in place of today's single `await foreach` over `WatchStreamAsync`.

### Reopen preconditions (any one)

1. A concrete scenario where output 2 must start during output 1's Wait, or where pause-acknowledgement latency matters.
2. A run-loop refactor that segments streams for another reason, for example a durable Wait.
3. A framework API that makes halt quiescence observable, which would remove the halt-versus-counter trade-off.

### Why defer

- **Hot-path rewrite.** The single stream is followed by invariants that assume one stream (abandon by grace, `BreakDrainFailure`, output selection, `EnsureQuiescent`, termination and ledger checks). Latent Wait changes that for every run.
- **Durability is unsolved.** A parked Wait has no persisted form. Delay parity needs a durable-Wait design first so that both share one run-loop segmentation. Doing the latent Wait alone would be redone.
- **Small benefit.** Supersteps are barriers, so a 1 s Wait beside a 5-minute agent call still resumes after the call. c1 is not Delay parity: a resume waits for all sibling work to halt.
- **Join gap.** A Join drains activation-wide, so a Wait's resume can still be held by an unrelated branch.
- **Alternatives exist today:** put the Wait before the Sequence or Fork, use a pinned child workflow that a top-level path calls, or schedule the later work from the host.
- **The parity-override precedent did not transfer.** Earlier overrides of Unreal parity were additive type-system slices; this one is a run-loop change with a hot-path blast radius.

### Spike gap tests added

[`LatentWaitMafSpikeTests`](../../tests/VisualAgentWorkflow.AgentFramework.Tests/LatentWaitMafSpikeTests.cs) now has 15 tests (were 12). They pin Agent Framework 1.26.0 behaviour, add no runtime code, and are deterministic (gates and signals, no clock or sleeps, so no fake `TimeProvider` was needed); they passed 5 consecutive runs.

- **Duplicate request id.** Two waits posting one id fault the run at registration (`An item with the same key has already been added`, wrapped in `Error invoking handler ...`); the continuation never runs.
- **A count that never returns to zero.** A response nothing consumes (the continuation edge rejects it) leaves the run `Idle` with no handler active but the stream-evidence counter above zero, so a quiescence rule based on the count alone never fires. The design needs a fault path for an unconsumed send.
- **A Wait in a loop.** With a fresh id per iteration and sends only after a halt, each iteration parks, resumes once and re-parks; no error.

### Placement message

`wait.placement` now names the alternatives: put the wait before the Sequence or Fork, or put the waiting work in a pinned child workflow that a top-level path calls, and notes that a waiting call inside a Fork branch is rejected too. The call variant says to put the call before the Sequence or Fork, on a top-level path.

## Latent Wait: design review outcome, owner-authorized build (2026-12-05)

The owner authorized building ("do it all, use your best judgment"), so a fresh three-role review (proponent, opponent, adjudicator as separate clean-context agents) settled how. **Outcome: BUILD latent Wait as three sequential tasks, opt-in, authored and mode-gated; only Wait becomes latent.** The reopen triggers recorded earlier are overridden by owner decision, not met; the earlier deferral reasons (hot-path rewrite, durability unsolved, supersteps are barriers) all still hold and are carried as gates and wording rules below.

**Mode member: keep an init-only `WaitConfiguration.Mode = "latent"`, omitted when serial; do not derive it.** Latent changes semantics (output 2 starts during output 1's Wait, resume waits on sibling halt, pause acknowledgement differs); deriving it from topology or from the host would silently change saved workflows, make one definition run differently per host and stop the hash describing the run. The runner's `hasLatentWait` is derived from the explicit member, so latent code is unreachable without an authored latent Wait. As a new member it takes the full fence: omitted when serial (existing hashes and goldens unchanged), a golden for the latent form, a reader row `latent-wait` on `**.wait.mode`, and recorded older-reader behaviour and rollback limit (an older validator rejects or ignores the member; a known limit like the child-Wait precedent).

**Increments (each failing-first, merged separately).** (1) Contract and gates, inert: the member, reader row and goldens, a Core predicate naming latent-eligible Waits (linear top-level Sequence output paths), an optional `IWorkflowLatentWaitGate` that fails closed, and a validator rule rejecting `mode = latent` with a distinct code until increment 3 so nothing can run it; all existing goldens unchanged. (2) Pure refactor with no behaviour change: extract the stream loop into a segment loop with exactly one segment when nothing is parked, as a SEPARATE method selected by `hasLatentWait` so non-latent runs keep the existing loop untouched (byte-identical is structural and tested), the post-loop block (`BreakDrainFailure`, abandon-grace, `activationBreakOutput ?? output`, the "produced no output" throw, `EnsureQuiescent`, ledger `ThrowIfActive`) stays once after the final segment; gate: the full AgentFramework, approval, linear Wait and Break suites unchanged plus a test that the segmented path is never entered without a latent Wait. (3) Behaviour (c1 halt-then-send), only after 2 is green and its diff reviewed: the Wait executor posts a wrapped `ExternalRequest` to a `RequestPort` and a continuation executor sits behind a null-rejecting `ExternalResponse` edge; timers only enqueue signals; at each halt take the gate lock, claim each due wait once (record `wait.elapsed` at claim), send under the lock, start a new segment; an idle halt with nothing pending falls through to the post-loop block once, and a mid-run halt never selects output or throws; per-invocation unique request ids and per-invocation `scopeAtRequest`; a single in-flight rebalance point; sibling failure settles `wait.cancelled` before the terminal; send checks the run is live; definition-derived `ConcurrentWaitLimit` capped by the host; checkpoints still reject Wait; reuse the `wait.*` kinds with an additive reason and add no event kinds or `UnresolvedWorkKind`; Studio's Sequence note and a Wait inspector mode driven by the same Core predicate.

**Verification for increment 3:** mutation checks each shown to fail the suite (remove claim-once, double-decrement in-flight, drop the in-flight rebalance, settle after the terminal, send after dispose); at least 50 consecutive passes of every new concurrency test; tests for pause, stop, cancel, abandon-grace, crash and restart reconciliation, duplicate and unknown responses, sibling failure during a wait and a branch-arm Wait; a three-role adversarial review of the actual diff of increments 2 and 3; a browser check of the Studio note. **Refused:** Fork branches, loops, child workflows, Approval beside a latent Wait, the c2 mid-run counter, durable or checkpointed Waits, any Delay-parity claim, defaulting latent, host-only mode, new event kinds. **Wording:** "Latent Wait lets sibling outputs run during the wait. Resume waits for sibling work to halt; this is not Delay parity." Keep "outputs currently run one at a time" for serial Waits.

## Latent Wait increment 1: inert contract built (2026-12-05)

Increment 1 of the ruling above is built; nothing can run latent. `WaitConfiguration.Mode` is an init-only `string?` declared last with `[JsonIgnore(WhenWritingNull)]` (`WorkflowWaitModes.Latent` is the only valid value), so every serial Wait serializes and hashes exactly as before (pinned serial goldens: top-level `3301618a...57e7`, Sequence `c590235e...faa8`; always-write mutation fails them). Reader row `latent-wait` with marker `**.wait.mode` (real serialized path `nodes.<id>.wait.mode`, confirmed with the exception-path regex): an older strict reader fails on the member and the row names it where present; the rollback limit matches the child-Wait precedent. `WorkflowWaitPlacement.LatentWaitVerdicts(definition)` returns one verdict per Wait by reusing `WaitsOnLinearSequenceOutputs`, `ReachableFromOpeners`, `LoopBodyNodes` and `OutputReach` (a test asserts it agrees with the serial Sequence lift); ineligible placements get `wait.mode.placement.not-in-sequence`, `.fork`, `.loop`, `.nested` or `.unproven` (no edge table). The validator rejects `mode = "latent"` with `wait.mode.unavailable` and any other value with `wait.mode.invalid`; only `wait.mode.unavailable` is draftable (an editable draft), the rest block like `wait.placement`, and strict `Serialize`, `Deserialize`, `ComputeHash`, `WorkflowRevision.Create`, `WorkflowPackageJson.Serialize` and package load of a tampered package all refuse a latent Wait, so no journal or store can receive one. `IWorkflowLatentWaitGate` (one member, `MaximumConcurrentWaits`) is a separate Core interface and `WorkflowLatentWaits.CanRun(definition, gate)` fails closed unless the host implements it; `WorkflowWaitOccurrence` gained a trailing optional `Mode`, so `Contains` also finds a latent Wait in a verified pinned child.

Failing-first was by mutation (each gate removed and shown to fail the new tests; the source was written before the tests): always-write Mode, a renamed marker (3 tests), a renamed `unavailable` code (8), non-draftable `unavailable` (6), disabled placement errors (2), a replaced `invalid` code (5), `CanRun` always true (2), every Wait eligible (4). Limits: the latent form cannot go through package, `FileRunJournal` or SQLite in this increment (only its draft golden `8127e348...0bc1`, the strict refusals and the tampered-package rejection are tested), so the store golden for the latent form belongs to increment 3, which must also remove `wait.mode.unavailable`; the runner is untouched and the gate is a helper-level check until increments 2 and 3 wire it; `WorkflowLatentWaits.Contains` sees only verified child workflows; no Studio change; a node whose id is literally `wait` with a stray node-level `mode` member would also match the row (harmless, noted in the registry).

## Latent Wait increment 2: segmented run loop built (2026-12-05)

Increment 2 is a pure refactor with no behaviour change. In `WorkflowRunner.cs` the existing `await foreach` and the whole post-loop block are untouched; the loop is now `if (ForceSegmentedRunLoop || HasLatentWait(definition)) (output, activationBreakOutput) = await ConsumeSegmentsAsync(...); else <original await foreach>`. `ConsumeSegmentsAsync` runs exactly one segment with the same per-event handling and returns the selected output and break output, and the single shared post-loop block runs once after it (kept as one inline copy so increment 3 can run it after the final segment). `HasLatentWait` is `WorkflowLatentWaits.Contains(definition)` (wired to the real mode member after merging increment 1); validation still refuses a latent Wait, so the segmented path is unreachable in production. `ForceSegmentedRunLoop` and the `SegmentedRunLoopEntries` counter are internal test seams.

Evidence: `SegmentedRunLoopParityTests` runs a 16-scenario corpus through both loops and compares events (kind, node, connection, scope, data; ids normalized), the terminal result or exception and the output: linear, pre-cancelled, linear with a recording gate, For Each, For Each Break, For Each agent failure, nested Fork/Join success, Fork/Join branch failure and mid-run cancel, direct MCP success and invalid input, Approval, Sequence outputs, Sequence host cancel without grace and abandoned after grace, and a linear Wait through `ControlledRun` with a manual clock. A test asserts the default path never enters the segmented loop, and 35 of 35 new tests passed 20 consecutive runs. Mutation results (honest limits): five post-loop invariant mutations (skip `EnsureQuiescent`, drop the ledger `ThrowIfActive`, skip the abandon-by-grace check, skip the `BreakDrainFailure` check, swap output selection) are NOT observable by parity because no healthy run reaches those states, so a source-structure test (each invariant appears once in `WorkflowRunner.cs`, the segment loop contains none of them, the path is chosen in one place) is the real guard and is brittle by nature; ignoring `ExecutorFailedEvent`, stopping after the first event and throwing "no output" per event were caught by parity; two mutations survived (dropping root activation-break capture, which no corpus scenario returns through `ExecuteCoreAsync`, and dropping the in-loop cancellation check, an equivalent mutant because the shared post-loop check covers it). Not in the corpus: root Break-drain failure, the body-local Sequence barrier, `WorkflowCall` children and checkpoint paths. Six existing test files had fixture members widened from `private` to `internal`; no test logic changed. Full AgentFramework suite on the merged tree passed (1697, 1 skipped).

## Latent Wait increment 2: adversarial diff review and the 2b fixes (2026-12-05)

A three-role adversarial review (proponent, opponent, adjudicator as separate clean-context agents) of the increment 2 diff, as the ruling required before increment 3. **Outcome: the extraction is behaviour-equivalent for non-latent runs and safe as shipped, but its safety rested only on validation refusing latent Waits, which increment 3 removes; two fixes (a "2b" slice) were required before increment 3 may enable any latent execution, plus optional hardening, all now built.** Confirmed in code by the adjudicator: `WorkflowLatentWaits.Contains` read only `Analyze(...).Waits` and ignored `Unverified` (an unresolvable child, a cycle, excess depth or a missing pin, which the closure's own documentation counts as "possibly containing a Wait"), so the runner and `CanRun` were fail-open for a latent Wait hidden behind an uninspectable child; `HasLatentWait` was evaluated per `RunAsync` scope after the run had started, so a throw would change non-latent behaviour; the source-text structure test was brittle (hard-coded line endings and indent, counted comments, bypassable by an alias or by moving an invariant into a helper); and the test seam was visible to Hosting through `InternalsVisibleTo`.

Built: `WorkflowLatentWaits.MayContain` is true when a latent Wait is found or `Unverified.Count > 0` and is what `CanRun` and the runner's `HasLatentWait` use (`Contains` keeps its precise meaning for other callers), so a latent Wait or any child the closure cannot inspect selects the segmented loop (judged right because the loop is parity-proven for non-latent runs; a test runs an unverified-child definition under the default and forced loops and compares terminals and events) and denies `CanRun` without a latent gate. `WorkflowRunner.LatentWaitScan` evaluates the closure once per root run, memoised per definition instance, immediately before `RunStreamingAsync` inside the run's try (a throwing evaluation fails the run before any detachable run is registered and is not memoised); child runners share the scan and a clear parent seeds its pinned child; `WorkflowWaitClosure.Walk` skips the bound computation for a definition with no Wait node; thread-local `Analyses` and `BoundsComputations` counters back the once-per-run tests. The segment loop's event handling is now `internal static ConsumeSegmentEventsAsync(IAsyncEnumerable<WorkflowEvent>, ct)` driven by scripted streams in `SegmentLoopBehaviourTests` (break capture, in-loop cancel and framework errors); the `BreakDrainFailure` test is a theory over both loops; the structure test now normalizes line endings and strips comments and is a secondary guard only. `ForceSegmentedRunLoop` and `SegmentedRunLoopEntries` are `[Obsolete]`, so production code including Hosting fails to compile (CS0618 under warnings-as-errors) unless it suppresses the warning on purpose (`#if DEBUG` was rejected because Release test runs exist).

Evidence: the new tests did not compile before the change (`MayContain`, the counters and `LatentWaitScan` did not exist), and on the pre-change code an unverified definition gave `CanRun == true`; mutations each shown to fail a test: dropping the segment loop's activation-break capture (killed by `SegmentLoopBehaviourTests`), dropping its in-loop `ThrowIfCancellationRequested` (killed), the runner using `Contains` (2 tests), `CanRun` using `Contains` (3), `MayContain` ignoring `Unverified` (5), dropping the child seed (1), dropping the memo (3), moving the evaluation after the run starts (2), and dropping the shared post-loop `BreakDrainFailure` throw (killed under both loops). Full AgentFramework suite 1719 (1 skipped) in the worktree; the new tests ran 20 of 20 clean. Limits: no malformed definition makes `WorkflowWaitClosure.Analyze` throw (null node entries, null edge values, null endpoints, dangling edges, null connection collections and Waits with no configuration all returned false before and after), so the adjudicator's failing-first malformed-definition test could not be written as asked; a test pins the pre-change terminals (a null execution edge gives Failed with no events, a null node entry gives a `NullReferenceException`) plus an ordering test and a throwing-evaluation test; the pre-change registration leak could not be observed directly; the top-of-run `WorkflowWaitOptions.ContainsWait` check still analyses per child and body run for a gate that is not wait-capable (existing behaviour, could be routed through the scan later); post-loop cancel, abandon-by-grace with a clean stream, "produced no output" and the `EnsureQuiescent` failure are not driven end to end under both loops (no deterministic way without faking `StreamingRun`; the shared caller holds them once); the memo lives as long as its runner. Increment 3 may now build on this.

## Latent Wait increment 3: behaviour built, reviewed and fixed (2026-12-05)

Increment 3 of the ruling is built: an authored latent Wait (`wait.mode = "latent"`) on a linear top-level Sequence output path now runs on hosts that implement `IWorkflowLatentWaitGate`; a host whose gate lacks it is refused with `wait.mode.unsupported` before any event, and `wait.mode.unavailable` is gone (`wait.mode.invalid` and the `wait.mode.placement.*` codes stay). The Wait registers with the gate, posts a wrapped `ExternalRequest` to a per-node `RequestPort` and ends its handler; a continuation executor behind a null-rejecting `ExternalResponse` edge records `node.completed` and continues, and the Wait's outgoing edges are re-sourced from it. Timers only enqueue "due" signals. `ConsumeLatentSegmentsAsync` reads one stream per halt; at a quiescent halt `ControlledRun.ReadQuiescentHalt` (under the gate lock) settles stop, cancel and dispose first, sets the in-flight count to 0 (the single rebalance point; registration does not touch the shared Sequence lane count, because a mid-superstep decrement acknowledged a pause while a sibling still ran), claims each due wait exactly once (recording `wait.elapsed` at the claim) and releases the slot and acknowledges a pause once; the runner then sends the responses under an async lock behind a liveness check and starts a new segment. A mid-run halt never selects output or throws "produced no output"; an idle halt falls through to the shared post-loop block once; a sibling failure settles parked waits `wait.cancelled` before the terminal; a response nothing consumes faults the run; duplicate, unknown or wrong-port responses are refused before the send. Each wait keeps its own `scopeAtRequest`; `ConcurrentWaitLimit` is the number of latent Waits in the definition, capped by the host gate's `MaximumConcurrentWaits` (default 8; `WorkflowWaitLimits.MaximumConcurrentLatentWaits = 8` is enforced at admission as `wait.latent.concurrent`). Payloads gain an additive `mode: "latent"` and `reason`; there are no new event kinds and no new `UnresolvedWorkKind`; checkpoints still reject Wait; there is no durable form. `SequencesWithWaitingOutputs` now means serial Waits only, with `SequencesWithLatentWaitingOutputs` and `StartsOutputsTogetherWithYieldingWait` for latent-only Sequences (a Sequence reaching both kinds stays one-at-a-time), a validator note `sequence.outputs.latent`, and Studio's Sequence note and a Wait Mode select driven by the same predicates (also fixed: `WaitDuration` was silently dropping the mode). The wording everywhere: latent Wait lets sibling outputs run during the wait, resume waits for sibling work to halt, this is not Delay parity.

**Adversarial diff review (three roles, then a single reviewer of the fix).** The proponent argued the invariants are each enforced once under a lock; the opponent found real defects; the adjudicator ruled do not merge as is, merge after a small 3b slice. Confirmed and fixed: (1) a cancel race: `ControlledRun.Cancel()` set the flag and signalled the loop before cancelling the token, so the loop could read a Stopping halt and throw an `OperationCanceledException` with an uncancelled token, which the runner's `when (cancellationToken.IsCancellationRequested)` filter missed, ending a user cancel as Failed with `SiblingFailed` settlements; fixed by making a host cancel its own outcome (`LatentRunStoppedException : OperationCanceledException`, accepted by both runner catch filters and settled Cancelled; `Cancel()` sets the flag under the lock, cancels the token outside it and signals last; `WorkflowLatentHalt` gained an optional `Cancelled` field, source compatible and binary incompatible for compiled three-argument callers, acceptable in an unreleased increment and it cannot be internal because the public gate returns it, so a third-party gate that reports Stopping without it degrades to the dispose path and the interface documents that it must set it); owner `Dispose()` semantics are deliberately unchanged (token never cancelled, waits settle `wait.interrupted`, the run ends Failed) and pinned by a test; a host cancel racing a dispose ends cancelled with the waits already settled interrupted; (2) an idle halt with a parked wait is now a named fault (`latent.parked-at-idle`) instead of a silent success or a misleading "no output"; (3) the runner refusal now uses `!WorkflowLatentWaits.CanRun(definition, gate)` (fail closed on an unverifiable child, consistent with `ContainsWait`; a wait-capable gate that is not latent-capable given an unverifiable child now gets the latent-unsupported message); (4) the `observationToken` is re-checked inside the send lock; and the log noise of a cancelled latent run in `LocalWorkflowRuntime` is suppressed. The adjudicator rated the opponent's claim that the claim step rebalances after an abandon mostly wrong (abandon follows a cancel, which makes the halt return Stopping before the rebalance); the Concurrent-environment assumption (`InProcessExecution.Concurrent` here versus the OffThread used by the spike) is recorded as a documented assumption and a framework bump must re-run `LatentWaitMafSpikeTests`.

Evidence: mutations each shown to fail a test: claim-once removed (9 tests), double decrement of in-flight at registration (3), in-flight rebalance dropped (3), settle after the terminal (9), send-after-dispose (1), segmented loop forced on for every run (6), Stopping mapped to Failed (2), `Cancel()` order swapped (1), no signal in `Cancel()` (2), dispose treated as cancel, `ThrowIfParked` dropped, the `closed` check dropped, idle and mid-loop `ThrowIfSentUnconsumed` dropped (the mid-loop one first survived and a test was added), `sentUnconsumed` without a lock (a 3000-send concurrency test), a shared `scopeAtRequest`, the Dispose signal dropped (the first test raced the loop and was fixed), and the refusal reverted to `Contains`. Surviving: dropping `SignalLatent()` in `Resume()` (no scenario needs it; defensive). A first mutation pass was contaminated because restoring a source file left an old mtime so MSBuild kept the stale mutated assembly; re-run clean after `touch` and recorded in the skill. Loops: the latent suites passed 30 of 30 consecutive runs (122 tests each) and the 200-iteration cancel test varies five modes (immediate cancel, cancel once the loop is parked on its signal, cancel while a sibling tool runs, cancel racing the timer advance, a variable number of scheduler yields before the cancel); the earlier "60 of 60" figure could not be traced to a loop in the repository, so it is not relied on. Persistence golden `8127e348301dc25211db46132cb2bb3573fe51ce007bd7e3cdd973fe34740bc1` (identical to the draft golden) is pinned through package, `FileRunJournal` and SQLite; the `latent-wait` reader row is asserted on the package. Browser (Studio): the latent Sequence note, the Wait Mode select with its honest text, a keyboard flip to Serial changing the note to the one-at-a-time wording, 375 px with no overflow, light theme contrast; not seen: a latent workflow run end to end from Studio, saving and reloading the mode, a restart run, the run viewer's note (render test only), dark-theme contrast beyond a screenshot.

Limits (documented in run-control.md): pause then due records `wait.elapsed` at the claim; a failed send leaves `wait.elapsed` with no completion; the nine-wait cap is enforced in two places (admission and registration); a latent Wait inside a child workflow and a latent plus a serial Wait in one Sequence are untested; Boolean Branch arm after a Wait is tested but a data edge from a Wait is only loosely pinned; a Break cannot run beside a parked wait by validation (a placement test, not a runtime one); Fork and Loop placement at runtime relies on validation (no runtime check built); the `observationToken` re-check inside the lock has no deterministic test; the "activated, not completed reads as parked" playback is a journal-prefix test with no viewer-text assertion; single process only; no durable or checkpoint form; Fork, loop, child and Approval-beside stay refused.
