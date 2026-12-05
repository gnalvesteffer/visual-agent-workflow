# Decision 0075: Approval payload privacy and exact-action review

**Status:** REVISE. The protected-lifecycle section below is a proposal; Stage 0 characterization is authorized; the v2 hash must be runner-computable (salt held on the action, commitment serialized); the commitment is not audit evidence; audit retention (A versus B) is an open owner decision; implementation Stages 1 to 5 are not authorized (see "Protected approval-payload lifecycle: review outcome (2026-12-05)")

**Date:** 2026-11-19

## Context

An Approval node captures the exact string input for the immediately following
MCP node. `WorkflowApprovalAction` stores that input and a SHA-256 input hash;
`ControlledRun` records the complete request in `approval.requested`, and
`WorkflowApprovalEvidence.Pending` reconstructs and validates the actionable
request from the event. The Studio approval panel displays the exact input so
the reviewer can inspect what they are authorizing. See [the approval
contract](../approvals.md).

This creates a direct MCP argument copy in ordinary run evidence, even if
`data.evaluated`, `tool.authorized`, or `tool.completed` later redact their
payloads. Removing the input from `approval.requested` without changing the
reader would break the approval flow; asking a reviewer to approve only a hash
would weaken exact-action review. Existing histories are append-only and may
already contain plaintext approval inputs.

## Adjudicated direction

The three-role review returned **REVISE**. Treat approval payload privacy as a
separate design gate. Preserve exact-action review while specifying who can
retrieve the action, how access is authorized, how the payload is bound to the
recorded request and eventual decision, what happens on process restart or
payload loss, and how legacy events remain readable. Do not change the current
approval evidence shape until that lifecycle has its own reviewed contract.

The review's suggestion to keep approval details in a live-only protected path
is a candidate, not an approved architecture. The development Studio's
placeholder actor and loopback restrictions are not a production
authentication boundary. A hash or fingerprint alone is not a substitute for
showing the exact action to the reviewer.

## Required contract before implementation

- The reviewer sees the exact bytes that will be dispatched, including the
  resolved MCP arguments, before approving.
- Approval binds the displayed payload to the root run/revision, nested call
  path, approval request, target node, reserved invocation, tool binding, and
  pinned contract. Missing, stale, or mismatched payloads fail closed.
- Ordinary run evidence distinguishes protected payload, absent payload, and
  legacy plaintext payload. New records do not silently look like empty input.
- The lifecycle specifies access authorization, storage ownership, retention,
  cancellation, terminal cleanup, process loss/restart, and store failure.
- Existing readers continue to interpret legacy events; no historical event
  is rewritten or presented as redacted when its contents are still plaintext.
- Tests cover file and SQLite histories, the live reviewer path, denied and
  stale reads, exact dispatched bytes, payload loss, and legacy playback.

## Parity dependency

The [nested MCP argument pin proof](0074-nested-mcp-argument-pins.md) may
continue on non-approval direct MCP routes after its own redaction and
compatibility gates pass. Nested pin authoring for Approval-wrapped MCP calls
remains gated until this decision's exact-action path is resolved. This
boundary does not claim that current run evidence, legacy history, or values
downstream from an MCP node are protected.

## Protected approval-payload lifecycle: proposed contract (2026-12-05)

**Status of this section: PROPOSAL. It has not had the three-role review (proponent, opponent, adjudicator), and
the decision's Status above stays REVISE.** Nothing here is implemented, and no behaviour in
[the approval contract](../approvals.md) changes until the staged plan below is reviewed and built. It answers each
item of "Required contract before implementation" from the code as it exists today.

### What the code does today (verified by reading, not by running)

- `WorkflowApprovalAction` carries `Input` (at most 16,384 characters, enforced in `WorkflowApprovalEvidence.MatchesDefinition`)
  and `InputHash`, an **unsalted** SHA-256 of the input. `ComputeHash()` is SHA-256 over the Web-serialized action, so
  the action hash also depends on the plaintext input.
- `ControlledRun.WaitForApprovalAsync` receives the action **in memory**, records `approval.requested` with the whole
  `WorkflowApprovalRequest` as `ExecutionEvent.Data`, and keeps the request in `pendingApproval`. `DecideApproval`
  compares `requestId` and `actionHash` with that in-memory request and never reads evidence. The dispatched bytes are
  the runner's own `message` variable (the runner checks `permit.ActionHash == action.ComputeHash()` and reuses
  `message`); the stored copy is not what is dispatched.
- Evidence is read for exactly two purposes: `WorkflowApprovalEvidence.Pending(snapshot)` (panel and viewer) and
  `RunSnapshot.Status`, which derives `waiting-approval` from the **kind** of the last approval event alone. A restart
  marks unfinished runs interrupted (`MarkUnfinishedAsInterrupted`), and an old request can no longer be approved. So
  the stored plaintext is needed for display and audit, not for approval or dispatch.
- Egress surfaces for events today: the run viewer event tables print `evt.Data` raw, Studio `GET /api/runs/{id}/events`
  returns events verbatim, the read-only observation API and its HTTP client return snapshots and event pages, and
  `WorkflowWorkEvidence` reads only `requestId` from the request. There is no run export feature.
- Studio's decision route uses the fixed actor `local-developer`. The only access control is development containment
  middleware (loopback peer, loopback `Host`, same-origin and `Sec-Fetch-Site` checks). The Studio source says in terms
  that this is not a production authentication boundary. **Production authentication and per-resource authorization do
  not exist in this repository.** `IWorkflowApprovalClient` and `LocalWorkflowRuntime.DecideApprovalAsync(..., actor)`
  accept an actor that a trusted host must derive; they are not an authentication system.
- **The approval event is not the only copy.** The runner also records the string that reaches an
  Approval node in `connection.received` (transfer data is the raw `message`), in `node.started` data (redacted only
  when the node or its source is a direct MCP node, so an Approval node whose source is not one records plaintext),
  and in the Approval node's `node.completed` data (`result`, which is reassigned to the resolved `message` after
  approval in unified schema 2.0). Removing the payload from `approval.requested` alone would therefore not remove the
  plaintext from history. This proposal treats those sinks as part of the contract (Stage 3), and every claim below is
  scoped to the approval-specific copies. Whatever an upstream node recorded about the same value is general data
  evidence and stays outside this contract.

### Decision under review: store option

| Option | Exact-action review | Audit after the fact | Restart | Operational cost |
| --- | --- | --- | --- | --- |
| A. Live-only, in the owning process (`ControlledRun` memory) | Preserved while pending | Lost once the request settles (only commitment and metadata remain) | Fails closed; request was already non-actionable | None; no key or store to operate |
| B. Protected side store keyed by approval id, host-supplied, with retention | Preserved | Preserved for the retention window | Fails closed unless the host re-owns the continuation (not available today) | Host owns encryption, access, retention, deletion, backup |
| C. Encrypted payload inside `approval.requested` | Preserved | Preserved as long as the key lives | Same as B | Key management, rotation and revocation do not exist; append-only history keeps ciphertext forever, so a later key leak exposes every payload |

**Proposed:** A as the shipped default, with B as an optional host seam defined now (so the contract does not have to
change later) and not implemented by the platform. **C is rejected for this milestone**: there is no key custody,
the history is append-only and copied between stores, and ciphertext in a durable log turns a future key compromise
into retroactive disclosure. The cost of A is stated plainly: after a request settles, an auditor can see that an
action with a given commitment was approved or rejected, by whom and for which tool and contract, but cannot read
what the arguments were unless the host chose B. That is the privacy-versus-audit trade and it is the reviewers' call.

### Contract, item by item

**1. Exact bytes shown and dispatched.** The reviewer reads the payload through a new optional capability
`IWorkflowApprovalPayloadReader` (read-only, separate from `IWorkflowApprovalClient` and from the observation API). It
returns the exact `Input` string for the one pending request owned by this runtime, together with `requestId`,
`actionHash`, and `commitment`. The runtime verifies `HMAC-SHA256(salt, UTF-8(input))` against the recorded
commitment before returning. Dispatch is unchanged: the runner keeps using its own `message`, and a new check compares
the commitment of the dispatched string with the request's commitment immediately before the target tool call, so a
divergence between displayed and dispatched bytes fails the node. The reviewer is never asked to approve a hash alone.

**2. Binding.** The existing action fields already bind run, root revision and hash, nested `WorkflowPath` (each call
node, pinned child revision and hash), executing revision, approval node and invocation, target node, reserved target
invocation, tool binding and contract hash. For a protected request the action hash becomes a **version-2 hash**:
SHA-256 over a domain-separated, canonically serialized binding that contains all of those fields, the
`payloadCommitment`, the input length, and `hashVersion: 2`, but neither `Input` nor the unsalted `InputHash`. The
commitment is `HMAC-SHA256(salt, input)` with a fresh 32-byte random salt per request. The salt is never written to
evidence. It exists in process memory (A) or in the protected store (B). The unsalted `InputHash` is dropped from
protected requests because it lets anyone confirm a guessed value, the same weakness
[Decision 0082](0082-immutable-record-type.md) already forbids for protected fields. The decision event is unchanged
in shape (`requestId`, `actionHash`, outcome, actor), so a decision binds to the commitment through the v2 hash.
`MatchesDefinition` keeps validating the definition-side identity for both forms. A missing, stale or mismatched
payload (wrong request id, request no longer pending, commitment mismatch, run no longer owned) returns no payload and
no approval is possible.

**3. Distinguishable states in ordinary evidence.** The new member goes on the request payload (`ExecutionEvent.Data`
JSON), not on the event envelope and not on the run header:

- `payload.state = "protected"` with `commitment`, `inputCharacters`, `hashVersion = 2`, and **no** `action.input` or
  `action.inputHash`. New protected records can never be mistaken for an empty input, because the discriminator is
  explicit and `Input` is absent rather than `""`.
- Legacy plaintext: no `payload` member and `action.input` present, exactly today's shape and hash.
- Absent: neither a `payload` member nor an input (a stripped, truncated, projected or malformed record). Readers classify it as non-actionable;
  it is never presented as protected.

Readers expose this as an `ApprovalPayloadState` classification (`LegacyPlaintext`, `Protected`,
`ProtectedUnavailable` when the process no longer holds it, `Absent`). Writers emit only the first two shapes.

**4. Persisted evidence change: new member, not new kind.** The repository's fencing rule for compatibility is to add
a new member rather than change a value, and the real-older-build finding in
[Decision 0080](0080-events-and-custom-entry-points.md) shows run-header reads are lenient (an older build silently
drops an unknown header member, and its file journal rewrites the whole snapshot on append). So this proposal touches
**neither the run header nor the event envelope nor any content hash**. `approval.requested` keeps its kind, because
`RunSnapshot.Status` derives `waiting-approval` from the kind, `WorkflowWorkEvidence` starts an unresolved approval
from it, and the viewer labels it. A new event kind such as `approval.requested.v2` would be ignored by older readers
(`UnknownEventKindTests` pins that no Core reader rejects an unknown kind), so an older build would report the run as
`running` while it is waiting and would not list the unresolved approval. The new member lives inside the `Data` JSON,
which stores and observers carry as an opaque string, so both stores round-trip it unchanged. The stores and
`RunStoreRecords.Validate` need no change.

**5. Who may retrieve, and how access is authorized.** The capability is host-implemented. The contract requires of a
host: authenticate the caller; authorize read access per run and resource, separately from decide access and from
observation access; derive the actor server-side, never from request JSON; serve the payload over a route that is not
part of the consumer observation group, with `Cache-Control: no-store`; keep the payload out of logs, exception text,
telemetry and URLs; and record who read which request in the **host's** audit store (reads are not appended to the run
evidence, matching [observation](../observation.md)). Studio's development implementation will serve it behind the
same loopback containment and placeholder actor as the decision route, and says so: this is development containment,
not a production control, and nothing in this proposal supplies production authentication. A host with no
implementation gets an approval panel that cannot show the exact input, and the panel then **disables** the decision
controls rather than offering approve on a hash. Retrieval is allowed only for the latest pending request at the live
position; scrubbing history or an already settled request returns a stale-read error and shows commitment metadata only.

**6. Lifecycle.** Under A: the runtime generates the salt and holds `(request, input, salt)` in `pendingApproval`,
and clears the input and salt in the existing `finally` that already nulls `pendingApproval`, so approval, rejection,
cancellation and terminal cleanup all drop the payload. The controller still holds the string in the runner's frame
until dispatch; that is unchanged and unavoidable. Under B: the host store write happens **before** the event append.
If the write fails, no request is recorded, the node fails with a named error, and nothing is approvable. If the
append fails after the write, the runtime deletes the stored payload; a retention sweep removes orphans. The store
deletes at terminal state unless the host sets a longer retention, and a deletion failure is reported to the host and
never silently ignored. Cancellation records `approval.cancelled` as today and discards the payload.

**7. Process restart and payload loss.** The continuation is process-owned today, so restart already makes the old
request non-actionable and the run `interrupted`. With a protected request the same history now classifies as
`ProtectedUnavailable` under A. Retrieval returns an explicit unavailable error, never an empty string. Under B, a
payload that is missing, unreadable or fails its commitment is also unavailable. No path approves or dispatches from
anything other than the live in-memory action. Reconciliation is unchanged and still lists the approval as unresolved
historical evidence (`WorkflowWorkEvidence` reads only `requestId`); payload availability is a reader classification,
not a recovery fact, and it adds no recovery or approval action. Whether to surface `payloadState` as optional
reconciliation detail is left open (below).

**8. Legacy and downgrade readers.** Existing events are never rewritten. Legacy plaintext requests continue to
validate through the unchanged v1 path and to display as today. They are labelled `LegacyPlaintext` (never
"redacted"). A protected request read by an **older** build: `JsonSerializer` with the Web defaults ignores the unknown
member and leaves `Action.Input` null, `Pending` requires a non-null input and a matching v1 hash, so it returns null:
no panel and no actionable request, status still `waiting-approval`, no crash. That reasoning is from the code; the
older-build path must be exercised in Stage 0 with a slim record read through the real default options before anyone
relies on it. An older build that appends to a new history preserves `Data` verbatim. Rolling back after protected
history exists means the older build cannot show those payloads, which is the intended behaviour.

**9. Redaction, export and viewers.** Protected events contain nothing to redact. Legacy events cannot be retroactively
protected in place. This proposal adds an opt-in **read-side projection** applied by the observation API, the Studio
events route and the viewer: it replaces `action.input` and `action.inputHash` with `payload.state = "withheld"`, labelled differently from `protected` because the source still contains plaintext. It
never mutates a store, defaults off (so historic exact-action review keeps working), and is a host policy. The viewer's
raw event table must route through the same projection. Local files and SQLite databases on disk keep legacy plaintext
until the host deletes or archives them, and this contract does not claim otherwise.

**10. Compatibility and hash impact.** Workflow content hashes, run-header hashes, layout/package formats, database
schema 2 and the legacy action hash are unchanged. Only protected requests carry a v2 action hash; an older reader
recomputing the v1 hash cannot match it, which is a second reason an older build fails closed. A new dependency on the
.NET HMAC primitives is not needed beyond the base library.

### Staged plan, gates and failing-first tests

Each stage lands behind the one before and is a separate reviewed change. A protected request is emitted only when
the host option `ProtectApprovalPayloads` is on, and that option defaults to **off** until Stage 5.

0. **Characterization (tests only).** Failing-first: a whole-history scan asserting the approved string appears in no
   event other than the allowed legacy forms (fails today and names every sink); a slim-record older-reader test over
   a protected-shaped request through the default Web options (pins the null-input behaviour); golden legacy request
   and action-hash bytes for file and SQLite histories. Gate: the sink list in this proposal is confirmed or amended.
1. **Core contract.** `ApprovalPayloadState`, the protected request record, commitment and v2 hash, classification in
   `WorkflowApprovalEvidence`, and unchanged legacy paths. Gate: legacy golden bytes identical; tests for each of
   protected, legacy and absent; salt/commitment mismatch and tampered-hash cases fail closed.
2. **Live path.** `ControlledRun` emission, in-memory custody and cleanup, `IWorkflowApprovalPayloadReader` on
   `LocalWorkflowRuntime`, a Studio route with `no-store`, and the panel fetch on demand with controls disabled when
   unavailable. Failing-first tests: reviewer sees the exact bytes; dispatched string equals displayed (fake MCP client);
   denied host policy and a stale or settled request return no payload; cancel, reject, approve and terminal each clear
   custody; a second runtime instance (restart simulation) reports `ProtectedUnavailable`; file and SQLite histories
   round-trip protected requests; legacy histories still play back.
3. **Sibling sinks.** Redact the approval-specific copies (the Approval node's transfer, start and completion data, using
   the existing `payloadState = "redacted"` vocabulary). Gate: the Stage 0 scan passes for approvals whose upstream
   recorded nothing; it is documented that upstream recorders are outside the claim.
4. **Egress.** The read-side projection for observation, the events route and the viewer. Failing-first: legacy plaintext
   is withheld under the projection, absent otherwise, and never labelled `protected`.
5. **Default flip and optional store B.** Only after the mixed-version policy is agreed, and B only with a demonstrated
   audit-retention requirement. Each is its own review.

### Explicit non-goals

No production authentication or authorization is supplied or implied; no recovery, replay or approval after restart;
no rewrite or deletion of existing history; no protection of upstream or downstream evidence, agent-loop tool calls,
model I/O or workflow Input/parameters; no key management or encryption feature; no new event kind; no change to
workflow, layout, package or database schema; no Studio-only behaviour; no recording of payload reads in run evidence;
no claim that the commitment hides low-entropy payloads from someone who also holds the salt.

### What this unblocks for records, and what it does not

If this proposal is accepted **and Stages 1 through 3 ship**, the single sentence in
[Decision 0082](0082-immutable-record-type.md) P2 that a protected record "cannot feed an Approval-wrapped MCP call
until Decision 0075's lifecycle is accepted" stops being a blocker, and nested pin authoring for Approval-wrapped
calls in [Decision 0074](0074-nested-mcp-argument-pins.md) can proceed to its own remaining gates. Accepting the text
alone unblocks nothing.

It does **not** settle the rest of P2. A per-field `public`/`protected` class, mixed-class rules, salted hashing of
protected record values in ordinary data and variable evidence, and record-aware redaction in `data.evaluated` are
separate designs (the commitment here is approval-specific, though the salted-HMAC idea can be reused). It does not
touch P1 declaration resolution, P3 capability gating or P4 migration and revision identity. The records first slice
should still reject `protected` fields, as P2 already recommends.

### Open questions the code could not settle

- Whether auditors need to read approved payloads after settlement (option B) or a commitment plus metadata suffices.
- The exact list of plaintext sinks for the Approval node and the approval-to-tool edge in each schema (explicit-graph
  and unified 2.0); Stage 0 must enumerate it by scan, and `node.completed`'s `result` handling needs a closer read.
- Whether a Blazor Server circuit rendering the payload counts as acceptable exposure (it crosses the SignalR channel).
- Whether reconciliation items should carry an optional `payloadState` string, given `HttpWorkflowRunObserver` rejects
  unknown enum values from a newer server (a string detail avoids that).
- Whether an older build really ignores the new member in every reader (inferred from Web options; untested).
- Whether the `ProtectApprovalPayloads` default should flip, and the supported mixed-version window.
- Multi-process hosts: live-only custody works only where the owning process serves the read, which matches today's
  single-owner model and says nothing about future distributed hosts.

## Protected approval-payload lifecycle: review outcome (2026-12-05)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of the proposal above.

**Outcome: AMEND/NARROW. The proposal is not accepted as the contract; Status stays REVISE; only Stage 0 (characterization tests, no product code) is authorized, plus the design decisions below.** Both advocates were partly right, checked in code. Right for the proponent: dispatch and decision use only the in-memory action (`ControlledRun.DecideApproval` compares the in-memory request id and action hash; the runner dispatches its own `message`), status derives from the event kind alone, and a new member inside the existing event's `Data` with no new kind and no header change is the right persisted shape. Right for the opponent: as written the v2 hash cannot be computed by the runner (`WorkflowRunner` builds the action from `message` and checks `permit.ActionHash != action.ComputeHash()` without the gate's salt), the dispatched-versus-displayed check is ceremony (one `message` variable already guarantees it), the plaintext sink list is incomplete (the runner also emits `data.evaluated` with the resolved arguments, plus `connection.received`, `node.started` and the Approval node's `node.completed` are plausible but unconfirmed, and upstream recorders are outside any approval-specific fix), the host authentication contract is aspirational (the only authentication is the `local-developer` actor and loopback containment), and the records P2 unblock is overstated.

**Decisions.** (1) Salt and audit: the runner generates the per-request salt and the commitment; the salt is a `[JsonIgnore]` member of the action and the commitment is serialized, so the v2 `ComputeHash()` is computable by runner and gate alike and the gate contract is unchanged (the four test fakes of `IWorkflowApprovalGate` are cheap to update). Under option A nobody can verify the commitment after settlement; the commitment buys binding of the decision to the action, no guess-confirmation and no plaintext, and is not audit evidence of content. Audit of content exists only if a host opts into store B, which must keep the input and the salt together. Drop the dispatched-versus-displayed check. (2) Store option: A is the default, B stays a defined seam only, C (encrypted in evidence) is rejected; audit retention is an explicit owner decision recorded here, not a silent default. (3) The payload reader is a second read surface acceptable only on the same footing as the existing decide route (loopback containment, development only) and must be described as such, never as a production control. Also accepted: the four-state classification (protected, legacy plaintext, absent, protected-unavailable), multi-process hosts unsupported, and the viewer's raw event table must use the read-side projection.

**Authorized now, Stage 0, failing-first, no product code:** (a) a whole-history sink scan that follows an approved sentinel string through an Approval-to-MCP workflow over File and SQLite histories and names every sink, including `data.evaluated`, upstream recorders and the agent paths (only `approval.requested` is confirmed today); (b) a slim older-reader test using the default Web options on a protected-shaped request, asserting `Pending` returns null (simulated, not a real older build); (c) golden bytes for the legacy request and action hash. Gate: the sink list is confirmed, then re-review before Stage 1.

**Deferred:** Stages 1 to 5; Stage 3 must be reworded so "approval-specific copies" is defined by the scan, not by assertion; the `ProtectApprovalPayloads` default flip, the mixed-version window (an older build shows `waiting-approval` with no panel and no way to decide) and the Blazor circuit exposure question wait for the Stage 2 review, and Stage 2 comes before the flip; the read-side redact-at-egress projection (default off) is the cheaper alternative the opponent raised and is to be re-reviewed as an independent option after Stage 0 because it also helps legacy history. **Records:** the P2 unblock claim is overstated. Even if all stages shipped, P2 still needs per-field classes, mixed-class rules, salted record evidence and `data.evaluated` handling (Decision 0082). P2 may assume only that the Approval-wrapped MCP lifecycle is under design; it may not assume it is accepted or that protected records can feed Approval-wrapped calls. The first records slice keeps rejecting `protected` fields.

## Stage 0 characterization results (2026-12-05)

Stage 0 is built as tests only, with no product code change: `ApprovalSinkScanTests` and `ApprovalLegacyStoreRoundTripTests` (Hosting), `ApprovalPayloadCharacterizationTests` (Core) and `ApprovalRealBrokerSinkTests` (Mcp). The sink scan runs the real `LocalWorkflowRuntime` through approve and reject on the File journal and SQLite with a sentinel as the approved input, for a linear schema 1.x variant (run input is the sentinel) and a unified schema 2.0 variant (run input `{"query":"<sentinel>"}`), and scans every persisted artifact (the File header and every event; every column of every SQLite table), matching case-insensitively. The expected sink set is pinned as data and the test fails on a new or a vanished sink (both mutation checks fail with a clear message). The same list holds for File and SQLite; no checkpoint or decision artifact contains the sentinel and no `tool.*` event does in any variant.

**Confirmed sinks** (event kind at node, JSON path): `approval.requested@approval: data.action.input` (all four runs); the run header `input` (caller-owned, all four); `node.started` at the input node and at the Approval node (all four); `node.completed` at the input node (all four) and at the Approval node (approve only); linear only: `connection.received` at the Approval node (approve and reject), at the MCP node, and at the output node (approve), `node.completed` at the output node, and `run.completed` data (approve; the result text, the tool's upper-cased input); unified only: `data.evaluated@input: data.value.query` (approve and reject) and `run.completed` data (approve, result text). The unified schema emits no `connection.received` events. The MCP node's own `node.started`, `node.completed` and every `tool.*` event are redacted in this runtime, and a real-broker leg (production `McpToolBroker` over stdio, File store, approve) confirms the fixture broker did not hide a leak. So `approval.requested` is not the only plaintext copy, and several sinks (the run header input, upstream `node.*`, `data.evaluated`, `run.completed`) are outside any approval-specific fix, which confirms the review's finding that Stage 3 as originally worded was vacuous for real workflows. The aspirational "no sink other than `approval.requested`" assertion is a documented skip.

Older-reader simulation (labelled simulated, not a real older build): a protected-shaped event (`action.input` and `action.inputHash` removed, `payload {state:"protected", commitment, hashVersion:2}` added) read with the default Web options gives a null input, `Pending` returns null, `Status` is still `waiting-approval`, and work evidence reports one unresolved Approval awaiting a decision keyed by the request id; the shape survives the File and SQLite stores verbatim, including after a later append. Golden bytes pin the legacy action JSON, the full request JSON, `ComputeHash()` for a fixed root action and a nested action, and their round trips.

Limits and gate: the sink list is confirmed only for the string-input and JSON-object-input paths above. Not covered: agent-node paths (`model.*` events and agent upstream recorders), nested `WorkflowCall` approvals, Loop, Fork and Sequence variants, a real-broker scan on SQLite or on reject, and derived hashes. Unified approvals in the Hosting runtime cannot use typed MCP pins (`ControlledRun.ValidateAction` requires an approval-to-tool data edge, and with no pins the approved input must be a JSON object), consistent with the pin-authoring gate here. The pinned paths are tied to current evidence formats (for example `data.QUERY` depends on the fixture upper-casing its output). Next, per the ruling: re-review before any Stage 1, including the independent read-side redact-at-egress option, now with a measured sink list.

## Approval payload privacy after Stage 0: second review outcome (2026-12-05)

Second three-role review (proponent, opponent, adjudicator as separate clean-context agents), run with the measured sink table, of what to build next: (R) a read-side "withheld" egress projection, (S1) the protected write-side Stage 1, or (N) nothing structural.

**Outcome: DEFER (N) with a docs-only slice. Do not build R, S1 or a list-view hide convenience now.** Checked in code: the observation endpoints return the raw snapshot and event page with no projection hook (listing and reconciliation are opt-in interface casts, so a decorator that missed one would fail open); the Studio `Program.cs` run routes return events whole including data, while the narrower route in `WorkflowEndpoints.cs` already omits data and is not a sink; the run viewer and the approval panel render the stored data and the exact input by design; the only redaction that exists is write-side (`payloadState:"redacted"` emitted by the runner and the MCP broker), and no read-side egress filter exists anywhere, so "withheld" would be a second vocabulary that blurs with it. Reasons: coverage fails open (the run header input, input-node events, `data.evaluated` and run completion data are outside any approval-keyed table, and checkpoints, the HTTP observer and the SignalR circuit are not audited), so approval-only surfaces would look clean while the payload stays in caller-owned input and the stores keep plaintext, which invites a false privacy signal; there is no production host, audience separation or consumer, and choosing a projection now would shape the custody decision that belongs to a production host; the keyed table is a permanent maintenance surface, unmeasured for agent, nested, Loop, Fork and Sequence paths; and a withheld default makes the approval panel the only plaintext surface. A loud operator warning in Studio Problems was also skipped, because the documented development-only posture covers it and it would need its own tests and wording ownership; revisit if a non-development host appears.

**Done:** `docs/approvals.md` gains a "Plaintext custody today" paragraph (no read-side redaction exists, stores keep plaintext, the confirmed sink list covers only the scanned paths and the unmeasured paths are named, development containment is not production authentication, do not put sensitive payloads in approval or run inputs, and a production host must define custody, audience and retention before any protected-payload stage or projection is considered); `docs/roadmap.md` states that approval and run inputs persist in plaintext with no redaction and are not for sensitive payloads. The Stage 0 tests remain the guard. **Records:** P2 may assume only that the approval payload lifecycle is under design (0075 REVISE, Stage 0 done); it may not assume protected, withheld or redacted approval payloads, a v2 hash or any egress filter, and R is not recorded as a dependency. Stage 1 stays unauthorized. **Reopen** when a production host exists that states custody, audience and retention, or when a workflow with sensitive approval inputs is recorded.

## Protected approval-payload write side: design review outcome (2026-12-05, owner-authorized)

The owner authorized building ("do it all, use your best judgment"), so a third three-role review (proponent, opponent, adjudicator as separate clean-context agents) settled how and how much. **Outcome: BUILD A NARROWED SLICE, labelled experimental, default off; approval-node sink redaction (the old Stage 3) is OUT; the Studio payload route is IN; the default flip is a separate review.**

Why Stage 3 is cut: the Stage 0 scan shows the run header input, input-node events, `data.evaluated` and `run.completed` hold the plaintext anyway, so redacting only the Approval-node copies would give a false privacy signal. Why a reader is in: a write-side slice with no reader would remove the exact input the reviewer must see.

In scope. (1) Core: an `ApprovalPayloadState` classification (Protected, LegacyPlaintext, Absent, ProtectedUnavailable), the protected request shape and a v2 hash; readers branch on `HashVersion` and the legacy paths are untouched. (2) Live path: a per-request salt and commitment generated by the runner, in-memory custody in `ControlledRun` cleared in the existing `finally`, an `IWorkflowApprovalPayloadReader` on `LocalWorkflowRuntime`, a Studio route `GET /api/runs/{id}/approvals/{requestId}/payload` with `Cache-Control: no-store` behind the same loopback containment as the decide route, and a panel that fetches on demand and disables the decision controls when the payload is unavailable. (3) Option `ProtectApprovalPayloads`, default off, and the Studio dev host does not enable it by default (an explicit opt-in labelled experimental), so the default run stays byte-identical.

Data shape: `approval.requested` keeps its kind and the change is inside `Data`, which gains `payload {state:"protected", commitment, inputCharacters, hashVersion:2}` with `action.input` and `action.inputHash` omitted; no `payload` member and an input present is LegacyPlaintext; neither is Absent; Absent and ProtectedUnavailable are non-actionable.

Hash design, resolving the deserialized-copy hazard found in review (`Pending()` recomputes `ComputeHash()` on a deserialized action, and `ComputeHash()` is `JsonSerializer.Serialize(this, Web)`, so any new member changes legacy bytes): the salt is never an input to the v2 hash. v2 is a separate method (for example `ComputeProtectedHash()`) selected by `HashVersion`, domain-separated and canonical over the binding fields, the commitment, `inputCharacters` and `hashVersion`; a deserialized copy needs no salt, so `Pending()` and `MatchesDefinition` verify v2 structurally from serialized fields alone. The salt is used for exactly one thing: the reader's in-memory check `HMAC(salt, input) == commitment` before it returns the payload. The legacy `ComputeHash` path is not touched and the Stage 0 golden bytes must not change. `ValidateAction` keeps the plaintext on the in-memory action.

Gates, in order, each failing-first: (1) Core classification and mutation tests (commitment, salt, input and `hashVersion` each fail closed; legacy golden bytes identical); (2) the live path (reviewer sees exact bytes equal dispatched bytes; custody cleared on approve, reject, cancel and terminal; removing the `finally` clear fails a test; a second runtime instance reports ProtectedUnavailable; File and SQLite round trips; flag off is byte-identical on both stores); (3) the Stage 0 sink scan re-run with the flag ON, asserting only `approval.requested` changes, as a deliberate documented diff to the pinned table; (4) a REAL older-build check of a protected history (record Status, panel and decision behaviour; if it cannot be run, ship it as unverified and say so); (5) Studio route and panel tests (stale or settled request returns no payload; disabled controls when unavailable; `no-store`); (6) docs. Wording: "the approval-specific `approval.requested` copy no longer carries the input; caller-owned and upstream sinks remain plaintext" with the sinks listed; never "private", "protected approvals" or "secure"; the commitment is binding, not audit evidence; development containment is not production authentication; an older build shows `waiting-approval` with no panel and no way to decide; agent, nested, Loop, Fork and Sequence paths are unmeasured.

Out of scope: Stage 3 redaction, the default flip, stores B and C, the read-side projection, multi-process hosts, any production or authenticated wording, and unblocking records P2 or 0074. Records P2 and 0074 may assume only that an experimental, default-off, development-only live lifecycle for the `approval.requested` copy exists; the first records slice keeps rejecting `protected` fields and Approval-wrapped pin authoring stays gated. Status stays REVISE, now with an experimental implementation. Reopen conditions for Stage 3 and the flip: a production host that states custody, audience and retention.

## Protected approval payload: experimental slice built (2026-12-05)

The narrowed write-side slice ruled above is built and is experimental: default off and development-only. Status stays REVISE. Core: `ApprovalPayloadState` (Protected, LegacyPlaintext, Absent, ProtectedUnavailable), `ApprovalPayloadDescriptor` (`payload {state, commitment, inputCharacters, hashVersion:2}`), `ApprovalPayloadProtection` (random 32-byte salt, `HMAC-SHA256(salt, input)` commitment, `Verify`, `Clear`), a separate `ComputeProtectedHash(descriptor)` that is domain-separated and never includes the salt or the input, `ComputeBoundHash` choosing v2 only when a protection is attached (legacy `ComputeHash` untouched), `WorkflowApprovalEvidence.Classify` and a `MatchesDefinition` branch so `Pending` verifies a protected request from its serialized fields alone, and new `IWorkflowApprovalPayloadPolicy` and `IWorkflowApprovalPayloadReader` (`IWorkflowApprovalGate` is unchanged, so custom gates and the test fakes get the legacy plaintext action). The runner generates the protection when the gate implements the policy and it is on, and checks the permit against `ComputeBoundHash`. `ControlledRun` persists `request with Action = ForEvidence()` (no input, no input hash, no salt), holds input and salt in memory only while pending and clears them in the existing `finally` and in `Dispose`; `ValidateAction` fails closed on a flag or protection mismatch and on a commitment that does not match the dispatched input. `LocalWorkflowRuntime.ProtectApprovalPayloads` defaults off and implements the reader. Studio: `GET /api/runs/{id}/approvals/{requestId}/payload` with `Cache-Control: no-store` (and `Pragma: no-cache`) on 200, 404 and 409 behind the existing loopback containment, enabled only by `WorkflowStudio:ExperimentalProtectApprovalPayloads` (default off, a warning logs at start when on); the panel fetches on demand at the live position only, shows the input only when the reply matches this request's id, hash, commitment and length, and keeps Approve and Reject disabled until a verified read.

Evidence. The sink scan with the flag on, over 8 scenarios (linear and unified, File and SQLite, approve and reject), shows exactly one change: `approval.requested@approval` disappears; the run header input, the Input and Approval node events, `connection.received`, `data.evaluated` and `run.completed` stay plaintext, and the flag-off table is unchanged. Flag-off histories match a build from before the slice (normalized full history compared with golden text produced on a detached worktree of `ee9c7aa7`), but with hashes masked, so legacy hash compatibility rests on the older-build read below. v2 golden values were cross-checked with an independent Python HMAC and SHA computation. **A real older build (`ee9c7aa7`) loaded File and SQLite protected histories:** status `waiting-approval`, `Pending` null, the approval panel renders nothing and the viewer shows no "Awaiting approval" label or Approve button, reconciliation reports `Approval/AwaitingDecision` keyed by the request id, a decision attempt throws `WorkflowApprovalConflictException` and records nothing, starting the older runtime marks the run `interrupted` and appends after the request with the request's `Data` preserved verbatim, and a legacy request written by the new build stays fully actionable with an identical recomputed hash (limit: the histories came from a killed process, so "decide while the older build is the live owner" does not occur). A stale `Core.dll` from a mutation script (MSBuild kept the mutated assembly because the restored source had an older mtime) first produced a false failure; the check was re-run on a clean rebuild and the pitfall is recorded in the quality-assurance skill.

Failing-first and mutation: the Core and live-path tests did not compile before the code; mutations caught include the commitment dropped from the v2 hash, `hashVersion` not required, Classify ignoring input presence, Pending using the legacy hash, `inputCharacters` dropped from the hash, a mutated legacy `ComputeHash` (Stage 0 goldens), the custody clear removed from `finally` (caught only by a direct `ControlledRun` test, because the run's `Dispose` also clears), plaintext persisted, the reader ignoring the request id, protection validation or the host-flag check removed, the default flipped on, the `no-store` header removed, the route returning 200 for unavailable, and the Decide guard removed. Survivors: the `MatchesDefinition` well-formedness check (redundant with `Classify`) and the reader's "decision already recorded" guard and the runtime's `accepting` check (defence in depth, untested). Real-browser pass (Studio, flag on): the panel showed the commitment, length 31 and the exact escaped input, approve completed with the exact uppercase of that input, the route went 200 then 409 `protected-unavailable` after settlement, a wrong Host, a cross-site `Sec-Fetch-Site` and a foreign Origin each returned 403, and after `kill -9` and a restart the run was `interrupted` with no panel and the route and decision endpoint returned 409; a default-off Studio wrote the legacy request. Not seen: the disabled-controls state in a browser (unreachable in single-process Studio, unit-tested only), a keyboard or accessibility audit of the panel change, and the raw event table and inspector still show the input via the upstream node events, as documented.

Limits: single process only; development containment is not production authentication; the commitment is binding, not audit evidence; Stage 3 redaction, the default flip, stores B and C, the read-side projection and multi-process hosts are not built; agent, nested, Loop, Fork and Sequence paths are unmeasured; cross-process, cross-restart and the Blazor circuit exposure of the input are untested beyond the single-process runs. Records P2 and 0074 may assume only that this experimental, default-off, development-only lifecycle exists.
