# Bounded parallel graph blocks

Current schema 2.0 accepts direct MCP tool nodes in static parallel branches.
Each tool is a normal branch step with its own configured binding, arguments,
node grant, invocation identity, and audit events. Branch tools execute
concurrently under the existing fork/join contract and contribute their text
results to the matching named join field. Denial or failure aborts the region
without a joined result; cancellation propagates through active calls. Completed
external effects in sibling branches are not rolled back. Approval nodes,
Loop nodes, and other unsupported control-flow nodes remain invalid inside
parallel regions. A complete static Fork/Join region can be contained by the
body of the workflow's single bounded Loop; it still obeys these branch rules,
and its matching Join must settle before control returns to Loop feedback.
Historical schemas retain their previous branch rules.

Unified schema 2.0 also allows a pinned `WorkflowCall` with a string result as
a branch step. The child call must settle before that branch can arrive at its
matching Join. JSON-result calls remain invalid as branch steps because this
Join contract accepts branch values as strings. Host grants and child workflow
identity continue to be validated and enforced by the existing call and tool
boundaries; a branch placement does not grant capabilities.

Nested Fork/Join is a parity target for unified schema 2.0, not yet a complete
supported authoring/runtime feature. Core validation now admits arbitrary
finite-depth nested regions when each child has exactly one parent-branch
owner; it also supports sequential root regions and rejects a child shared
across sibling owners or a join paired to a different fork. The public
runner completes a normally validated graph combining three nested levels
with a later sequential root region, and public-path failure/cancellation
regressions verify that no partial joined result is emitted. In Studio, right-
clicking an eligible execution edge and choosing **Insert parallel region**
creates a two-branch Fork/Join skeleton in schema 2.0. Insertion rewrites only
that execution route; data wires remain untouched and can be connected
explicitly afterward. Studio can also select and remove a nested region: it
previews the matching Fork/Join, removes descendant regions, and reconnects
execution within the owning branch. Surviving data consumers are named in the
confirmation and left as an editable invalid draft. Fork activation admission
records its matching Join, expected branches, and parent lineage before any
branch is dispatched; accepted Join arrivals record which branch results
reached the barrier. Passive playback reconstructs zero-arrival and
partial-arrival activations, branch counts, and nesting depth at a selected
event prefix. Join lifecycle and run failure/cancellation remain separate, and
the run inspector displays the projection without execution.
Older schema-2.0 histories retain their status/progress records and are marked
as lacking recorded arrival lineage.
File/SQLite reopen is verified for nested success plus zero/partial-arrival
failure and cancellation. Three-level nested definitions also round-trip
through workflow packages and project releases. Existing regions support
adding/reordering branches and removing empty branches through the matching
Join. At runtime, a duplicate or otherwise failed arrival latches that Join
activation as failed, so already-queued later arrivals cannot complete it; a
focused state regression covers duplicate-then-final ordering, and file/SQLite
runner proofs cover duplicate arrivals after a completed Join. A 2026-12-05 review
found no publicly valid topology that delivers a second message for an accepted
branch (the validator allows one pin, one outgoing edge per step and one owner),
and gate-driven public-runner tests pin one Join completion per activation;
duplicate delivery from a fault outside the validator's model, and a
scheduler-level proof for it, remain unverified. The accepted
end contract has no separate schema, capability, or fixed-depth gate.
See [Decision 0076](decisions/0076-nested-fork-join-composition.md).

Schemas 1.14–1.31 support up to four sequential, explicit two-branch blocks. Schema 1.32 adds a configurable 2–8 branch region in an explicit execution graph. In either form a parallel block is a visible fork and barrier, not an arrangement of nodes that happen to sit side by side. Each branch receives the same incoming string and produces one string result. Historical schemas do not support nested regions; unified schema 2.0 validates and executes strict nested regions. Fork admission and accepted-arrival lineage are persisted and reconstructed passively. Store replay covers success, failure, and cancellation. Three-level nested graphs round-trip through workflow and project packages. Studio can add, reorder, and remove empty branches from an existing nested region through the Join owned by that Fork, without changing sibling regions or data wires. The Join activation latches a duplicate or otherwise failed arrival and rejects later arrivals. For unified schema 2.0, Join completion waits until Agent Framework finishes delivering the current superstep batch to the Join executor; a controlled duplicate/final-arrival regression proves no Join completion or downstream Output when both are in that batch. This callback does not account for active descendants that have not yet dispatched a Join message; the broader admission/drain proof remains in progress. Branch IDs are stable identities and cannot be renamed in place, and populated paths must be cleared before branch removal.

```mermaid
flowchart LR
    Input[Connected string path] --> Fork[Parallel fork]
    Fork -->|branch_1| A[Branch 1 anchor]
    Fork -->|branch_2| B[Branch 2 anchor]
    A --> AWork[Branch 1 processing]
    B --> BWork[Branch 2 processing]
    AWork -->|branch_1| Join[Barrier join]
    BWork -->|branch_2| Join
    Join --> Result[JSON: branch_1 and branch_2]
    Result --> Next[Optional JSON selector]
```

Choose **Parallel block** from the node library while an ordinary string connection is selected. Studio inserts a fork, two named branch anchors, and a matching join. If the old path continued into a string node, Studio adds a root JSON selector after the join so that continuation remains valid. If the old path ended at Output, Output becomes JSON typed. The first block uses schema 1.14 or preserves a newer existing schema. Adding a second block upgrades the draft to schema 1.20, which supports up to four sequential blocks while leaving earlier schema definitions limited to one.

To add another legacy block, select a string connection after the previous block's selector and insert **Parallel block** again. Each block has its own join, progress events, and JSON result. In unified schema 2.0, right-click an eligible execution wire and choose **Insert parallel region** to add a nested or root two-branch execution skeleton. The edit keeps data wires unchanged; connect node data pins separately where needed. Insertions at branch-anchor and barrier inputs are unavailable because they would break region ownership. To remove a unified-schema region, select its Fork, Branch, Join, or a node inside it and choose **Remove parallel block…**. Studio previews the smallest containing region and its matching Join. Removing a nested region preserves its parent and reconnects execution inside the owning branch. If removed data outputs fed surviving nodes, the preview identifies them; removal leaves those consumers disconnected in a saveable draft with Problems to resolve. Editing existing regions' branch count, identity, and order remains in progress.

In legacy schemas 1.14–1.31, add deterministic text operations, Agent nodes, or MCP tools after either branch anchor. In historical schema 1.32 regions, branches use straight Agent paths. Current schema 2.0 also permits direct MCP nodes in these static branches; each has its own configured binding, arguments, node grant, invocation identity, and audit events. Tool denial or failure aborts the region without a joined result, and cancellation propagates through active calls. Completed external effects in sibling branches are not rolled back. Loop nodes remain invalid inside parallel branches. Schema 2.0 permits a complete static Fork/Join region inside the body of its single bounded Loop; the Loop validator treats that region as one body step while this parallel validator remains authoritative for matching, ownership, and branch-path rules. The Join continuation must be the only route back to Loop feedback, and the Fork activation identity and loop-iteration identity are preserved across the Join. Collaboration rendezvous and other unsupported control-flow nodes remain invalid in loop bodies. Nested regions follow the bounded support status described above. The branch anchors must remain the first nodes after the fork, and each path must connect to the join input with the same branch ID. These paths are acyclic. Schema 1.33 adds one rendezvous to the schema 1.32 topology and keeps its before/after Agent paths linear. Schema 1.34 is the bounded exception described below. Schema 1.35 defines two ordered rendezvous phases with separate phase-scoped snapshots and grants; its full contract is in [two-phase parallel Agent collaboration](parallel-agent-collaboration-phases.md). Existing compatible pin rewiring is available; drafts with incomplete or mismatched paths show validation issues and cannot be published or run. The JSON selector can turn the complete result or one named field back into text.

The runner maps the fork to explicit Agent Framework messages and uses the framework's concurrent in-process execution environment. Historical schemas route join arrivals through Agent Framework's fan-in barrier. Unified schema 2.0 sends each connected arrival directly to the VAW Join executor, which correlates by fork activation and branch ID; this supports repeated activations of the same static source executors. Join output is a deterministic JSON object with the configured branch IDs, capped at 16,384 serialized characters. Node, transfer, join-progress, completion, and failure events preserve the values and actual connections for playback; replay performs no agent or tool calls.

If a branch fails or the run is cancelled, the workflow does not produce a joined result. External effects already completed by another branch are not rolled back. Agent/MCP services must tolerate concurrent calls when authors place them in separate branches. The bound for legacy sequential blocks is four blocks per workflow, two branches per block, 256 total graph nodes, and 16,384 characters per joined result. There are no loops, dynamic branch counts, nested joins, or distributed transactions.

Each block can be removed by selecting any of its fork, branch, or join nodes and choosing **Remove parallel block…**. Studio previews the complete affected region before confirmation, reconnects the original incoming path to the following node, and makes the edit undoable. Published workflow revisions and recorded runs remain immutable.

See [architecture](architecture.md), [the user guide](user-guide.md#run-two-paths-in-parallel), and [roadmap](roadmap.md) for implementation status.

## Configurable parallel regions in schema 1.32

The current fork/join is fixed to two branches and is implemented on the legacy data-edge scheduler. Modern explicit graph schemas schedule through `ExecutionConnections`; their data `Connections` are not activation routes. A safe N-way extension must therefore use a new schema contract, not widen legacy pins. Existing two-branch definitions keep their exact serialization, hash, validation, and replay behavior.

Schema 1.32 now has engine-level support for one static fork-to-join region with 2–8 fork-owned branch descriptors. Each descriptor has a stable machine ID, presentation label, and branch-anchor node ID. Execution pin IDs derive from the stable ID, never from array position or editable label. Fork outputs activate their matching anchor; each anchor and branch path carries the ID to the corresponding join input. Branch routes are straight acyclic paths whose terminal activation supplies that branch's final string result. The join waits for one result per descriptor and emits a bounded JSON object keyed by stable branch ID; property order is ordinal ID order, not completion or presentation order.

Data wires remain lazy and do not schedule. The completed join is an explicit runtime data producer, like an Agent's recorded runtime output: after all arrivals are correlated and the result size is checked, its JSON value becomes available to downstream pure data consumers. The workflow Output can then return that value, and a later selector can pick a field. This contract avoids hiding branch scheduling in data edges. A new runtime join value is never visible while the join is incomplete.

Runtime arrivals are keyed by run, fork activation, and stable branch ID. Duplicate, unknown, or mismatched arrivals fail the region. A branch failure cancels siblings where possible and produces no aggregate; cancellation likewise records no partial output. Completed external side effects are not rolled back. The initial schema excludes nested or repeated fork activations, loops, conditionals within branch regions, cross-join paths, bypasses, and concurrent approval branches. Keep the established 16,384-character aggregate bound for the first release. The eight-arm scheduler must be shown to complete without a barrier waiter holding scarce execution capacity; the schema's eight-branch ceiling does not silently promise unlimited host resources.

Core validates this region, projects stable named execution pins, and runs branches concurrently through Microsoft Agent Framework. Runtime join arrivals use the same invocation ID as the fork and are keyed by branch ID; an incomplete or failed fan-in never produces a partial value. The aggregate remains capped at 16,384 characters. A deterministic three-branch and eight-branch runtime test covers concurrent completion, named JSON results and failure without output. Existing schemas retain their original pins and scheduling behavior.

Studio can create a 1.32 region from a valid 1.31 graph whose Input first activates an Agent or Boolean Branch and whose Output still returns the input text. The author chooses 2–8 branches; Studio inserts the fork, named anchors, and join as one undoable edit and routes the join's JSON result to Output. Labels can be edited without changing stable IDs or wire endpoints. The fork inspector can append branches up to the eight-branch limit, reorder branch pins, and remove an empty branch while at least two remain. Each edit updates the fork descriptors, anchor and matching join pins atomically. Populated branches cannot be removed until their Agent nodes have been moved or deleted; Studio does not silently discard authored work. Removing the complete region restores the original Input-to-Output value path and is undoable. Current schema 2.0 supports Agent and direct MCP steps in these static branches; historical schema 1.32 definitions remain linear Agent paths, and schema 1.34 adds only the Boolean routing described below. Loops and approvals remain unsupported in the Studio-created straight branch paths; nested regions currently require definition-level authoring because the Studio editor does not yet support them.

Playback remains event-based and never invokes live agents or tools. Existing schemas retain their original pins and scheduling behavior. Schema 1.33 adds one collaborative rendezvous with phase-specific grants and passive playback; repeated barriers remain deferred. Tests cover stable named pins, branch-count limits, add/remove/reorder, label changes, removal/undo, concurrent three/eight-arm execution, and failure without partial output. See [the user guide](user-guide.md#run-configurable-parallel-branches) for the Studio authoring flow.

Schema 1.33 supports one collaborative rendezvous per static region, with bounded phase-specific channel grants, an immutable release snapshot, finite timeout, all-or-nothing join, journal validation, and passive playback. Conditional routing within that collaborative region remains deferred. Schema 1.35 defines exactly two ordered barriers, separate phase boards/snapshots, and exact phase/role grants; Core schema validation is implemented, while runtime integration is separate work. See [schema 1.33 collaboration](parallel-agent-collaboration.md) and [schema 1.35 phases](parallel-agent-collaboration-phases.md).

## Branch-local Boolean routing in schema 1.34

Schema 1.34 allows at most one existing Boolean Branch per branch of a static schema 1.32 fork/join region. Both possible outcomes remain inside the owning branch and reach its matching stable-ID join input exactly once. A local node may receive both potential paths from the same Boolean Branch; runtime execution activates only the selected edge, so local reconvergence does not wait for both arms and is not a second fan-in. Each owning branch still contributes exactly one result to the final join.

The region validator explores both statically possible outcomes and rejects escapes, cross-branch edges, duplicate or missing join arrivals, bypasses, cycles, unsupported nodes, and additional Boolean Branch nodes. Nested/repeated forks, loops, approvals, and merges remain outside this schema's supported branch topology. Incomplete drafts remain saveable with diagnostics; strict publication and run validation reject them. Schema 1.33 collaboration retains its linear pre/post-rendezvous paths until phase-aware grant and barrier invariants have dedicated coverage.

Studio can add a Boolean Branch inside a schema 1.32 region; that edit upgrades the draft to schema 1.34. Connect its Boolean condition data input and both route pins, then wire both outcomes through the owning branch to the matching join. Execution activation and branch-decision evidence carry the fork activation ID and stable branch ID. Playback uses those recorded events and never evaluates the condition again. Schema 1.32 and 1.33 definitions retain their prior serialized bytes and runtime behavior.

See the focused [branch-local routing contract](parallel-branch-routing.md), [architecture](architecture.md), and [user guide](user-guide.md#route-within-a-parallel-branch).
