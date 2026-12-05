# Approve an exact MCP action

Schema 1.5 adds `core.approval` version `1.0.0`. An approval node immediately precedes one explicit MCP tool node and holds the current string value until a trusted host records an approve/reject decision. The backend owns the wait; closing the browser does not decide or cancel it.

```mermaid
sequenceDiagram
    participant Agent as Agent and condition
    participant Child as Pinned child workflow
    participant Gate as Approval executor
    participant Journal as Run journal
    participant Reviewer as Authorized host control
    participant Tool as MCP broker
    Agent->>Gate: Selected string value
    Agent->>Child: Enter immutable child revision
    Child->>Gate: Exact nested approval and selected value
    Gate->>Journal: Root identity + scoped path + exact action
    Note over Gate: Release execution permit while waiting
    Reviewer->>Journal: Read captured request
    Reviewer->>Gate: Request ID, action fingerprint, decision
    Gate->>Journal: Recorded decision and host actor
    alt Approved
        Gate->>Tool: Same input and reserved invocation ID
        Tool->>Tool: Recheck host policy and pinned contract
        Tool->>Journal: Actual tool outcome
    else Rejected
        Gate->>Journal: Node and run failure, no guarded tool call
    end
```

## What is approved

The request binds the run ID, immutable revision ID/content hash, approval node/invocation, target MCP node, reserved target invocation ID, logical tool binding, contract hash, exact string input and input SHA-256. Its action fingerprint is SHA-256 over the platform's JSON serialization of that captured action. The request has its own fresh ID and timestamp. The configured prompt is part of the pinned workflow definition; it does not specify tool arguments or grant capabilities.

After approval, the next MCP invocation uses the reserved invocation ID and unchanged input. This correlates `approval.requested` with actual `node.started` and `tool.*` evidence. There is no intermediate transformation between approval and the target tool. The broker still checks node-local requirements, host policy, budgets and contract identity. An approved action can be denied or fail at the broker; approval cannot broaden permissions or guarantee an external outcome.

Approvals inside pinned child workflows use the same control path. Their action still names the root run/revision/hash, and additionally includes each call-node ID and pinned child revision/hash from root to the executing child, plus the executing definition identity. The request event's `ScopeId` must match that path. The controller revalidates every embedded child snapshot and the final approval-to-MCP edge before accepting a decision. An altered revision, path, scope, node, tool contract, input, or action hash is rejected. This establishes identity only; the host must still authorize each child MCP node independently.

This milestone guards explicit `core.mcp-tool` nodes. It does not intercept tool calls made inside an agent loop, approve arbitrary provider-selected calls, approve all future actions in a run, or impose mandatory host approval on workflows that have no approval node. Hosts still own deployment review and authorization over definitions and run controls. The local MCP fixtures remain read-only; no live external write or live LLM is validated here.

**Placement.** An approval must not sit inside a Sequence output of a Sequence with more than one output. Validation rejects it with `approval.placement`, because those outputs run concurrently and an approval would pause one output while its siblings keep running. Approvals on the root path, after a Fork/Join region, and in a loop body are not affected. See [Decision 0081](decisions/0081-latent-and-time-based-work.md#approval-placement-rule-2026-11-25) for the migration path.

## Author and review

1. Configure an MCP tool node in the designer. Select **Require approval before tool** on that card. This inserts a separate approval node as one undoable edit.
2. Edit **Approval prompt for …** (1–2,000 non-whitespace characters), organize the graph, save and publish.
3. Run the exact publication. When its selected path reaches approval, status becomes `waiting-approval`. Other admitted workflows can execute while it waits.
4. Review **Recorded action approval**: tool binding/contract, target node, action/input fingerprints and **Exact tool input**. Select **Approve recorded action** or **Reject recorded action** through a control-enabled client.
5. Approval continues the same run. Rejection records the decision and fails the run before the guarded call. The unchosen conditional arm never requests approval.

Approval action input remains plaintext in run evidence and the pending reviewer path. Ordinary direct-MCP invocation evidence now redacts argument/result content, but that does not protect approval requests. A characterization scan (`ApprovalSinkScanTests`, `ApprovalRealBrokerSinkTests`) of approved and rejected local runs on the File and SQLite stores found the approved string in `approval.requested` (`action.input`), the run header input, `connection.received` (including the one that delivers it to the MCP node) and `node.started`/`node.completed` on the Input and Approval nodes, and, on unified 2.0 runs, `data.evaluated`; after approval, the tool's result text also reached the Output node events and `run.completed`. The MCP node's own `tool.*` events did not contain it. That list covers only the scanned fixtures and is not a protection claim. Prompts and inputs are rendered as text, not trusted HTML. Remove the approval step before deleting the guarded tool or replacing it with a non-tool operation. New nodes/conditionals cannot be spliced between an approval and its target. Tools can still be changed to another approved binding in a draft, but that produces different content for future publications; it does not alter an active request.

**Plaintext custody today.** No read-side redaction or egress filter exists: the observation endpoints, the Studio run routes that return event data, the run viewer's raw event table and the approval panel all return or render the stored events and the exact action input as recorded, and the File journal and every SQLite column keep that plaintext on disk, so anyone with file, database, backup or run-directory access sees it. The sink list above is confirmed only for the string-input and JSON-object-input paths that were scanned; agent-node paths (`model.*` events and agent upstream recorders), nested `WorkflowCall` approvals, Loop, Fork and Sequence variants, a real-broker scan on SQLite or on reject, and derived values are unmeasured, so treat them as possibly leaking. Studio's `local-developer` actor and loopback containment are development containment, not a production authentication boundary. Do not put sensitive payloads in approval inputs or run inputs. The [experimental protected request copy](#experimental-protected-request-copy) (default off) removes only the approval-specific `approval.requested` copy; a production host must still define custody, audience and retention before any further stage or read-side projection is considered ([Decision 0075](decisions/0075-approval-payload-privacy.md)); the Stage 0 tests fail if a sink appears or disappears, which is the signal a later decision needs.

## Experimental protected request copy

`ProtectApprovalPayloads` is an **experimental option, default off** ([Decision 0075](decisions/0075-approval-payload-privacy.md), write-side slice). Nothing above changes while it is off: Studio's default run does not enable it, and the approval history is the same as before on the File and SQLite stores. When an operator turns it on (`LocalWorkflowRuntime { ProtectApprovalPayloads = true }`, or an `ApprovalPayloadProtectionOptions` instance registered before `AddLocalWorkflowRuntime`; Studio: `WorkflowStudio__ExperimentalProtectApprovalPayloads=true`, which logs a warning at start), new approval requests change in exactly one place: **the approval-specific `approval.requested` copy no longer carries the input.**

```mermaid
sequenceDiagram
    participant Runner as Runner
    participant Gate as ControlledRun
    participant Journal as Run journal
    participant Panel as Approval panel
    Runner->>Runner: Per-request salt, commitment = HMAC-SHA256(salt, input)
    Runner->>Gate: Action with input and protection (in memory)
    Gate->>Journal: approval.requested with payload and commitment, no input
    Gate->>Gate: Hold input and salt in memory while pending
    Panel->>Gate: Read payload (latest live request only)
    Gate-->>Panel: Exact input, after the HMAC check
    Panel->>Gate: Decision with the version 2 action hash
    Gate->>Gate: Clear input and salt (approve, reject, cancel, stop)
    Gate->>Runner: Permit; the runner dispatches its own message
```

- **Shape.** `approval.requested` keeps its kind. `Data` gains `payload {state:"protected", commitment, inputCharacters, hashVersion:2}`, and `action.input` and `action.inputHash` are omitted. A request with no `payload` and an input is `LegacyPlaintext`; neither is `Absent`; a protected request this process does not hold is `ProtectedUnavailable`. Absent and unavailable requests are non-actionable. Workflow, layout, package and database schemas, the event envelope and the legacy action hash are unchanged.
- **Hash.** Protected requests use a separate version 2 hash over the binding fields (every action member except input and input hash), the commitment, the input length and `hashVersion`. The salt is never a hash input, so a deserialized copy verifies the request from its serialized fields alone. A flipped commitment, input length, `hashVersion`, state, binding field, or a re-added input fails closed.
- **Custody.** The runner generates the salt and commitment. `ControlledRun` holds the input and salt in memory while the request is pending and clears them on approve, reject, cancel and owner stop. Anything that is not the live pending request returns no payload. The runner still dispatches its own `message`; the reader's displayed input is that same string, which the live tests compare byte for byte against what the tool receives.
- **Reading.** `IWorkflowApprovalPayloadReader` (implemented by `LocalWorkflowRuntime` and `PublishedWorkflowClient`) returns the exact input only for the live pending request, after checking the HMAC. Studio serves it at `GET /api/runs/{runId}/approvals/{requestId}/payload` with `Cache-Control: no-store`, behind the same loopback containment as the decision route; that containment is development containment, not production authentication, and no production control is claimed. The panel fetches the input on demand at the live position only, shows the commitment and length instead of an input fingerprint, and disables **Approve** and **Reject** until it has read an input for exactly this request. A read-only or historical position shows that the input is not stored in the history.
- **Mixed versions.** An older build reading a protected history shows `waiting-approval` and an unresolved approval in reconciliation, with no approval panel and no way to decide, and `WorkflowApprovalEvidence.Pending` is null. This was checked by building the commit before this slice in a detached worktree and loading File and SQLite histories written by the new build with its real readers: Status stayed `waiting-approval`, reconciliation listed the approval as awaiting a decision keyed by the request ID, the run viewer showed the status but no approval label, the approval panel rendered nothing, a decision attempt threw the approval conflict exception, starting that older runtime marked the run `interrupted` and appended after the request without altering its `Data`, and a legacy request written by the new build stayed fully actionable there. After a restart the run is `interrupted` and the request cannot be decided by either build.
- **What it is not.** The commitment is binding (it ties a decision to the action), not audit evidence of content: after the request settles nobody can verify what was approved, and there is no store that keeps the input. Only the approval-specific `approval.requested` copy changes. The run header input, the Input and Approval nodes' `node.started`/`node.completed`, `connection.received`, `data.evaluated` (schema 2.0), `run.completed` and any upstream node record or caller-owned copy remain plaintext; with the option on, the sink scan (`ApprovalSinkScanTests`) shows `approval.requested` as the only difference from the table above. Agent-node, nested `WorkflowCall`, Loop, Fork and Sequence paths are unmeasured. It makes no confidentiality claim for the history: the File and SQLite stores still hold the other copies, a single process is assumed (multi-process hosts are unsupported), and nothing here is a production or authenticated control. Stage 3 redaction of the Approval node events, a default flip, a protected audit store and a read-side projection are not built.

Verification: Core classification, tamper and golden-byte tests; live-path, custody-clearing, second-instance and File/SQLite tests; the flag-off history compared with a build before this slice; the sink scan with the option on; Studio route and panel tests; a real older-build read of a protected File and SQLite history; and a real-browser pass in Studio (panel shows the exact input and approves; after a process restart the run is interrupted with no panel).

Manual pause is independent: resume cannot approve a request, and approving while paused does not resume the run. After approval, the continuation reacquires the shared execution permit and respects any pause before advancing. Approval waits count toward the existing 32-context admission limit. Cancel stops the wait without dispatching the guarded action. Cancellation after approval is best effort and cannot roll back an already dispatched tool.

## Host APIs and attribution

`IWorkflowApprovalClient.DecideApprovalAsync(runId, requestId, actionHash, approve)` is an optional control capability. `LocalWorkflowRuntime`, `PublishedWorkflowClient` and local-runtime DI expose it; existing clients do not have to implement it. The development implementation uses the explicit placeholder actor `local-developer`.

A trusted consumer host can call the runtime overload with a server-derived actor:

```csharp
await runtime.DecideApprovalAsync(runId, requestId, actionHash, approve, authenticatedActor);
```

Authenticate/authorize the caller, load the exact request, check resource/workspace permissions and derive `authenticatedActor` on the server. Do not accept actor names or grants from request JSON. The overload validates bounded attribution text but is not an authentication system. An embedded app can wrap its authorized backend in `IWorkflowApprovalClient` and pass it to the viewer.

The development Studio exposes:

| Request | Result |
| --- | --- |
| `POST /api/runs/{runId}/approvals/{requestId}/decision` with `{ "actionHash": "…", "approve": true }` | Record approval and return 202 with the current snapshot |
| The same body with `approve: false` | Record rejection and return 202; the run then fails |

Unknown runs return 404. Invalid/missing fields return 400; extra JSON fields, including `actor`, are rejected. Stale, cross-run, opposite or no-longer-owned requests return 409. A matching retry acknowledges the original decision/actor, even after terminal cleanup, without adding another event or dispatching another call. Concurrent identical decisions have the same one-record behavior. These routes inherit the Studio's development-only loopback/origin restrictions; they are not production authenticated controls.

`IWorkflowApprovalGate` is the adapter's optional trusted execution capability. The local controller implements it alongside the execution gate. A low-level direct runner without an approval coordinator fails closed at an approval node. A custom host coordinator must provide its own decision policy, evidence, cancellation and lifetime handling; the interface alone is not a security boundary.

## Audit and observation

The same sequenced writer records `approval.requested`, `approval.approved`, `approval.rejected` and `approval.cancelled` alongside node/model/tool events. Requests include exact action metadata; decisions include request ID, action fingerprint, outcome and host actor. A rejection is distinct from a tool failure. An approval record is not proof the action dispatched or completed; inspect the matching target invocation's evidence.

The recorded viewer shows pending details at the selected event prefix. For nested requests it highlights the parent workflow-call node and shows the call path and executing child revision alongside the target action. Controls appear only at the latest live position when a control-enabled client is supplied. Scrubbing over a historical request cannot submit a decision. `WorkflowApprovalPanel` is also independently embeddable. The read-only [consumer observation API](observation.md), HTTP observer and observation panel do not expose approval commands; readers may inspect the captured request without receiving control authority.

## Persistence and failure boundary

Request/decision evidence is flushed to the local journal, but the waiting continuation remains process-owned. Graceful shutdown cancels waits. A host restart marks unfinished runs interrupted; old unresolved requests cannot be approved to recover them. There is no automatic retry of an approved MCP call or recovery of uncertain external effects. Durable checkpoints, approval expiry, multi-user/workspace authorization, notification delivery, retention/redaction and recovery/reconciliation remain planned.

Layout schema 1.0, package format 1.0 and database schema 2 are unchanged. Old schema hashes remain valid because absent approval properties are omitted. Schema 1.5 retains conditional string graph semantics and adds the approval-target constraint. Whole workflows can be packaged/versioned; linear-only reuse rejects approval/control-node graphs until control-aware prefab expansion is designed.

## Evidence

Backend tests verify exact input/tool/invocation binding, duplicate/concurrent decisions, stale/cross-run denial, pause independence, broker denial after approval, cancellation and restart/crash snapshots. Nested-call tests verify root and child revision binding, event scope matching, invalid child revision rejection, parallel approval validation, and read-only playback highlighting. Adapter tests prove a missing coordinator cannot auto-approve. `python3 scripts/approval_smoke.py` authors the real scripted Agent → Condition → Approval → MCP → Output path, checks reload and other-run progress, approves/rejects/cancels exact requests, rejects actor/origin forgery, verifies actual tool invocation correlation and confirms playback is read-only. The agent is the deterministic fixture, not an LLM.
