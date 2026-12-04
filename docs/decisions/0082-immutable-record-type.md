# Decision 0082: Immutable record type (Blueprint-struct analogue)

**Status:** PROPOSED, deferred after three-role review (2026-11-24); not implemented. No slice is authorized until the prerequisites in "Review outcome" are designed. Prerequisite 2 (shared canonical encoder) is done as a no-behavior-change refactor; prerequisites 1 and 3-6 have PROPOSED designs below that are not accepted or implemented. See "Prerequisite status and proposals (2026-11-25)".

**Date:** 2026-11-24

## Context

Confirmed current behavior:

- `WorkflowDataTypes` defines `string`, `boolean`, `integer`, `number`, `json`, `array<json>` and `array<T>` for primitive `T`; `WorkflowDataTypeCatalog` lists each with a `TypeVersion` of `1.0.0`, and `AreCompatible` requires exact type-ID equality with no implicit conversion (`src/VisualAgentWorkflow.Core/WorkflowDataTypes.cs`).
- Arrays are bounded at 64 items, depth 32, and 16 KiB (`WorkflowJsonArrayLimits.cs`, `WorkflowArrayLiteral.cs`). Operations return new values and do not mutate (`WorkflowTypedArrayOperations.cs`).
- Equality exists only for primitives (`WorkflowPrimitiveValueEquality.cs`); it throws for containers.
- The roadmap defers records, maps and sets "after stable field identity and portable key/equality/order rules are demonstrated". The capability matrix marks typed values and variables "Partial, bounded". [Decisions 0066-0072](0066-unified-typed-array-values.md) cover arrays.

Today a structured value must be `json`, which is untyped and addressed by JSON Pointer. A pointer path names a field by its display key, so renaming a key silently breaks every consumer. This is the gap an Unreal struct fills without Unreal's object model.

Everything below is a proposal.

## Options

1. **Keep `json` only.** No new surface, but no named, typed, rename-safe fields.
2. **Immutable `record` (proposed).** Declared fields with stable IDs and typed pins.
3. **Full struct parity with maps and sets.** Rejected for now; see "Deferred".

## Direction

**Declaration.** A workflow, package or project owns a `record` declaration. It has a stable record ID, a monotonically increasing record revision, and an ordered list of fields. Each field has a stable field ID (opaque, generated once, never reused), a mutable display name, a type, and an optional default. Every field is required. There is no null or optional field in the first slice, matching `SupportsNull=false` in the catalog.

**Type identity.** The type ID is `record<recordId@revision>`. Compatibility is exact-identity, the same rule as `AreCompatible`. A different revision is a different type, and nothing converts implicitly. Studio may offer an explicit, validated migration node or action, but that is out of scope here.

**Rename and compatibility.**

- Changing a display name does not change the revision or the canonical bytes.
- Adding, removing or retyping a field, or changing a default, bumps the revision.
- Removed field IDs are tombstoned and never reused.
- Existing pins keep their pinned revision, so upgrading is an explicit edit.

**Allowed field types.** The allowed types are `string`, `boolean`, `integer`, `number`, `json`, `array<primitive>`, `array<json>` and one level of nested `record`. Nesting is limited to depth 2. A record may not reference itself, directly or transitively. `array<record>` is a separate staged step (see Proof plan).

**Bounds.** The limits are 32 fields per record, 16 KiB canonical size (the existing array payload cap), and `json` or array fields bounded by their existing limits. The sum is checked after construction, not per field. The 65,536-byte per-invocation evidence budget from Decision 0071 applies unchanged.

**Canonical serialization and hashing.** The canonical form is a JSON object keyed by field ID, not display name. Keys are sorted by ordinal UTF-8 byte order. It uses the existing canonical encodings: integers as signed 64-bit, numbers as finite doubles with the repo's current number-spelling rule, no insignificant whitespace, and strings as UTF-8 with the existing escaping rules. The declaration serializes with the same key ordering. Package and revision hashes include the declaration, so renames are hash-visible while values are rename-stable. A byte-identical round trip through workflow and project packages is a gate.

**Nodes (all pure; no execution pins).**

- `core.record.make`: one input pin per field, keyed by field ID, plus a `record` output. All fields must be connected or defaulted.
- `core.record.get`: a `record` input, with the field chosen by field ID, and one typed output.
- `core.record.with` is optional and deferred to its own slice. It takes a record and one field, and returns a new record.

Validator rules:

- Both endpoints of a record wire must pin the same revision.
- A field ID must exist in the pinned revision.
- A pin type must equal the declared field type.
- A missing required field is a diagnostic, not a runtime error.
- A declaration cycle is rejected.

**Difference from bounded JSON.** JSON is untyped and path-addressed, and it preserves numeric token spelling. A record is closed, so unknown fields are rejected, and it is typed per field, addressed by stable ID, and the schema is versioned. A record has no null, no extra keys, and no pointer addressing. Converting between the two is an explicit node (`record.toJson`, `json.toRecord`) with strict validation. Neither conversion is implicit.

**Equality and ordering.** None in the first slice. Records cannot be compared, used with `array.contains`, or sorted. `WorkflowPrimitiveValueEquality` stays primitive-only. A later proposal may add field-wise equality over primitive fields only, but nothing here depends on it.

**Evidence and redaction.** The data-evaluation and variable evidence budgets apply. Redaction is per field ID, and fields inherit the existing redaction classes of their types. Display names are not recorded in value evidence, so a rename cannot change historical evidence. Over-budget records are summarized by type, revision and hash, never truncated mid-value.

**Catalog, versioning and older readers.** Add a catalog entry for the record family with `IsContainer=true`, `SupportsNull=false` and `SupportsImplicitConversion=false`. Record declarations carry an explicit format version. An older reader that sees an unknown record type, declaration version or node ID must fail closed in validation, run admission and passive playback. It must never degrade to `json`. There is no schema or capability gate; this ships in unified schema 2.0 as additive behavior.

**Interactions.**

- *Variables.* Run-scoped record variables follow Decision 0071: canonical default, exact Get/Set pins, versioned evidence, and checkpoint rejection.
- *`array<record>`.* This reuses the array operations once the record canonical form is proven. Contains and sort stay unsupported.
- *Graph-function ports.* Exact-identity ports, as in Decision 0069.
- *Direct-MCP argument pins.* A record may be projected to a declared closed-object argument only through an explicit record-to-JSON node. Approval-wrapped calls stay excluded per [Decision 0075](0075-approval-payload-privacy.md).

## Deferred: maps and sets

Maps and sets need portable key identity, canonical key ordering, equality, hash and collision rules, and deterministic iteration. Float and string normalization are unresolved, and none of these rules is demonstrated yet. Records need none of them, because fields are addressed by ID and canonical order is the sorted ID order. If records prove stable, they supply the evidence the roadmap asks for.

## Evidence required (staged proof plan)

1. Core unit tests first. Cover canonical bytes and hash determinism, rename invariance, revision bump rules, bounds and cycle rejection, and exact-identity compatibility. Add a validator matrix for make/get pins and an older-reader fail-closed test.
2. Pure make/get through the public runner, including recorded evidence and redaction.
3. File and SQLite reopen and passive playback, and workflow and project package round trips preserving bytes and hashes.
4. Studio declaration authoring with browser verification of rename, add and retype diagnostics.
5. Record variables, then graph-function ports, then `array<record>`, then the optional `with` node, then MCP projection.

## Open questions

1. Should field IDs be author-supplied or generated? Is a revision integer sufficient, or is a content hash needed for cross-package identity?
2. Where does a declaration live (workflow, project library, or both), and how do packages resolve and pin it?
3. Is depth-2 nesting with 32 fields and 16 KiB the right first bound? Should `json` be permitted as a field type at all?
4. Is an explicit migration node required in this slice, or is an exact-revision-only policy acceptable?
5. Should `with` ship in the first slice or stay separate?
6. Is no equality at all acceptable, or is field-wise primitive equality the minimum for usability?
7. Which redaction class should a record inherit when its fields have mixed classes?
8. Is fail-closed with no schema or capability gate sufficient for older readers, or is an explicit declaration-format version check also needed in package import?

## Review outcome (2026-11-24)

Three-role review (proponent, opponent, adjudicator). **Ruling: defer; do not ship staged proof steps 1-2 as proposed.** Record the prerequisites below and revisit. The proponent's slice is sound in shape, but its central premise, that `record<id@rev>` is "one more parsed family", is false in this codebase.

### Claims verified (read-only)

- **True:** the catalog is static and string-matched. `WorkflowDataTypeCatalog.All` is a fixed array, and `IsSupported` and `AreCompatible` are pure string checks with no context argument (`WorkflowDataTypes.cs:57-77`). A record type depends on a user declaration, so a resolution context must be threaded through every caller, which is a signature change, not a parser addition.
- **True:** about 21 `IsArrayType`/`IsPrimitiveArrayType` call sites exist across 12 files (Validator 6, GraphFunctions 2, VariableEvidence 2, VariableSnapshots 2, and one each in WorkflowRunner, LoopVariableTopology, CheckpointFrames, WorkflowDefinition, WorkflowGraph, TypedArrayOperations, VariableEditing). The audit is real and the count matches the proponent's.
- **True:** node contracts are static with a `TypeVersion` check and a `HasDynamicPins` flag (`GraphEditing.cs:803-807`; `GraphClipboard.cs:144`). `core.record.make` needs per-declaration pins, so it is a dynamic-pin node and hits those paths.
- **True:** the array byte cap is 16 KiB, while `WorkflowJsonArrayLimits.cs` itself holds only the item count (64) and depth (32). A 32-field record of `json` or array fields could exceed 16 KiB unless the sum is checked after construction, which the draft already specifies. The opponent's 512 KiB figure is a worst case that the post-construction sum check would reject, so it is an argument for the check, not a blocker.
- **False (overstated):** "no `-0` canonical double rule". `WorkflowArrayLiteral.cs:124` emits `"0"` when `number == 0d` (which covers -0) and otherwise uses `ToString("R", InvariantCulture)`. A rule exists but lives in array code, is not a pinned cross-type contract, and has no test tied to record hashing. It needs promotion to a shared, documented encoder, not invention.
- **Not verifiable as stated:** "2.0 already shipped, so a capability gate is needed". The roadmap treats 2.0 as the current authoring identity (`roadmap.md:44-48`), and the draft's "no gate" claim contradicts the fail-closed requirement for older 2.0 readers. This stays an open prerequisite.

### Why defer, not the alternatives

- Revision-in-type-id makes every field edit a breaking change with no migration (draft open question 4), which makes the first slice hard to use.
- Declaration location (open question 2) decides whether the type ID can be resolved at all, so it cannot be left open.
- Mixed-class redaction (open question 7, Decision 0075) is a privacy risk, so it must be settled before evidence is recorded.
- The opponent's schema-validated `json` alternative is not adopted. It is a separate design that needs its own decision (a closed-object annotation on pins and variables plus `object.get` by field ID). It is noted here as the cheaper candidate to evaluate first, and it does not need a new type family.

### Prerequisites before any slice

1. A declaration-resolution design: location (workflow, project or both), package pinning, and how `IsSupported`/`AreCompatible` and descriptor lookups receive that context. This includes a plan for the ~21 call sites and dynamic-pin node contracts.
2. A shared, pinned canonical encoder for double (including -0), int64 and UTF-8 strings, extracted from `WorkflowArrayLiteral`, with golden-byte tests.
3. A field-class redaction policy for mixed-class records (extends Decision 0075).
4. A capability gate or explicit declaration-format version check for older 2.0 readers.
5. A migration or revision-identity policy (content hash versus integer revision).
6. Evaluate the schema-validated `json` annotation alternative against records using these same criteria.

### First slice, once prerequisites 1-4 are accepted

Flat-field records only: generated field IDs, declaration plus revision, `record<id@rev>` with exact identity and no null or implicit conversion, canonical bytes and hash sorted by field ID, pure `core.record.make` and `core.record.get`, validator rules, and fail-closed handling for unknown record types or nodes. Core unit tests and a validator matrix come first. Nesting, `array<record>`, `with`, variables, function ports, MCP projection, migration and Studio UI stay deferred.

The roadmap and capability matrix already describe records as a proposal only, so neither contradicts this ruling and neither was changed.

## Prerequisite status and proposals (2026-11-25)

Records remain deferred and unimplemented. This section records the one prerequisite that is now true in code and
the unaccepted design proposals for the rest. Every "PROPOSED" item below is a design candidate: no declaration,
`record<...>` type ID, node, validator rule, package field, or evidence shape described here exists.

### Prerequisite checklist

| # | Prerequisite | State |
|---|---|---|
| 1 | Declaration-resolution design | PROPOSED (P1); not accepted |
| 2 | Shared canonical encoder with golden-byte tests | **Done (implemented 2026-11-25).** |
| 3 | Mixed-class redaction policy | PROPOSED (P2); depends on Decision 0075, which is itself REVISE |
| 4 | Capability gate or format-version check | PROPOSED (P3); not accepted |
| 5 | Migration / revision-identity policy | PROPOSED (P4); not accepted |
| 6 | Evaluate schema-validated `json` first | PROPOSED comparison (P5); not accepted |

### Done: shared canonical value encoder (prerequisite 2)

`WorkflowCanonicalValueEncoding` (`src/VisualAgentWorkflow.Core/WorkflowCanonicalValueEncoding.cs`) is now the one
place that spells canonical primitives. `WorkflowArrayLiteral.TryNormalizeValue` calls it; output is byte-identical to
the previous inline code. Pinned rules:

- Numbers must be finite (`TryFormatNumber` returns false; `FormatNumber` throws for NaN or infinities). Zero,
  including negative zero, is `0`. Every other double uses `ToString("R", InvariantCulture)`, for example `1E+21`,
  `5E-324`, `1.7976931348623157E+308`, and `123456789012345678` becomes `1.2345678901234568E+17`.
- Integers are signed 64-bit decimal; values outside the range are rejected by the array parser, not the encoder.
- Booleans are `true` and `false`.
- Strings are written by `Utf8JsonWriter` with its default encoder: the output is ASCII, with non-ASCII and
  HTML-sensitive characters (`<`, `>`, `&`, `'`, `+`, `"`) escaped as uppercase `\uXXXX`. **No Unicode normalization is
  applied**: precomposed and decomposed e-acute produce different bytes and are different values. A record must not
  assume otherwise; adding normalization later would change existing array hashes and needs its own decision.
- No insignificant whitespace. `json` array elements keep their original tokens (for example `1.0`, `-0`) apart from
  whitespace; that is not the number rule and is not shared.

Verification: `WorkflowArrayCanonicalBytesGoldenTests` was written and run against the pre-extraction code (all but one
hand-guessed expectation passed; the guess was corrected to the observed value) and again after; the whole Core suite
passed unchanged. `WorkflowCanonicalValueEncodingTests` pins the encoder directly. Not extracted: other `"R"` call
sites (`WorkflowParameters`, `WorkflowVariableSnapshots`, `WorkflowRunner`, `WorkflowRunner.StructuredProof`) still
format numbers independently, mostly as display or prompt text. Whether they must converge is open and is not needed
for records, which would call the shared encoder directly. They use the same `"R"` format, but the shared zero
collapse is not applied to all of them, so folding them in could change bytes and was deliberately not done here.

### P1. Declaration resolution (PROPOSED)

**Problem.** `WorkflowDataTypes.IsSupported` and `AreCompatible` are pure string functions with about 21 call sites in
12 files. `record<id@rev>` is meaningful only relative to a declaration, so something must answer "does this type ID
exist, and what are its fields" without every caller needing a new argument.

**Candidates.**

| Option | Where the declaration lives | Pro | Con |
|---|---|---|---|
| A. Workflow-scoped list | `WorkflowDefinition.Records` (new optional, omitted when empty), part of the executable JSON and its hash | Self-contained; hash and package carry it; old hashes preserved when absent; export/import and playback need nothing external; matches how graph-function snapshots are embedded (schema 1.27) | Copy per workflow; two workflows with the same logical record have unrelated declarations; a called child workflow must expose its record types through its interface |
| B. Package or project library | Separate catalog item referenced by ID and revision | One definition shared by many workflows | Execution depends on an external lookup; the definition hash no longer pins behavior; reopen and passive playback need the catalog; breaks "published definitions are immutable and self-describing" unless the resolved declaration is also snapshotted |
| C. Interface-level only | Declared on a workflow interface (parameters and outputs) | Smallest | Cannot type internal pins or variables; useless for `make`/`get` |

**Recommendation: A, with B only as an authoring-time source that is copied into the workflow (copy-on-insert, as with
reusable pipelines and graph functions).** The definition stays self-contained, so run admission, playback and package
validation never consult a catalog. Cross-workflow identity (a record crossing a workflow-call boundary) is by
canonical declaration content hash plus the declared record ID, checked at the call node.

**Threading context without a global signature change.** Keep the existing string overloads for non-record types and
make them return false for any type ID with the `record<` prefix. Add one resolution step in the validator, run
admission, and graph-function/variable validators: an immutable `WorkflowRecordCatalog` built once from
`definition.Records` and passed to the few places that must answer record questions. Callers that only handle
primitives and arrays (most of the 21 sites) keep their current behavior and must treat an unresolved `record<...>`
as unsupported, so a missed call site fails closed rather than degrading to `json`. A test enumerates the call sites
and asserts each rejects a record type ID that has no catalog. This is a proposal: whether a missed site truly fails
closed must be proven per site before acceptance.

**Rejected here:** a process-global registry. It makes `IsSupported` context-free in name only and breaks
determinism across hosts.

### P2. Mixed-class redaction (PROPOSED)

**Grounding.** Decision 0075 is REVISE: approval payload privacy has no accepted lifecycle, and ordinary run evidence
today retains typed-array values in full, charged against the 65,536-byte evidence budget
(`WorkflowArrayEvidenceBudget`). The only existing redaction vocabulary is `payloadState = "redacted"` with
`inputCharacters` on direct-MCP `tool.authorized` events (`McpToolBroker`). There is no per-value or per-field
sensitivity class in the code today, and no type carries a class. The Direction text above ("fields inherit the
existing redaction classes of their types") therefore describes something that does not exist.

**Proposal.**

1. A record field has an explicit author-declared class: `public` (default) or `protected`. The class is part of the
   declaration, so it is hash-visible and revisioned. The type of a field never implies a class.
2. A record's effective class is the maximum over its fields. Any `protected` field makes the whole record value
   protected for evidence purposes: the record as a unit is summarized, never partially shown.
3. A protected record in evidence is recorded as `{ type, revision, payloadState: "redacted", canonicalBytes, hash }`
   where `hash` is a SHA-256 over canonical bytes salted per run, so equal values in different runs are not
   correlatable and low-entropy values (booleans, small integers) cannot be confirmed by hash alone. An unsalted hash
   would let anyone with a candidate value confirm it, and must not be used for protected fields.
4. A `public`-only record may retain per-field values within the existing budget. When over budget, summarize by type,
   revision and hash; never truncate mid-value (unchanged from the Direction).
5. `record.toJson`, MCP projection and any node that turns a record into text or JSON preserve the class: its output
   is protected if the record was. A protected record cannot feed an Approval-wrapped MCP call until Decision 0075's
   lifecycle is accepted.
6. Display names are never recorded in value evidence (unchanged).

**Open:** a hash does not let a reviewer see what ran; this proposal is consistent with 0075's statement that a hash
alone is not a substitute for exact-action review, so protected records need the 0075 protected-payload path before
they can be used in approvals. Until 0075 is resolved the first slice should reject `protected` fields instead of
inventing a lifecycle (all fields `public`, no per-field class), which makes the mixed-class question moot for the
first slice while keeping the declaration format room to add the class later.

### P3. Capability gate and format-version approach (PROPOSED)

**Grounding.** Repository policy and the version-compatibility skill treat schema 2.0 as the current additive
authoring identity, with no schema or capability gate per feature (the Wait slice, Decision 0081, row 23, adds none and
documents that fail-closed old-reader behavior is unbuilt). Old readers also ignore unknown event kinds. An older 2.0
build that meets an unknown node type fails in validation, but an unknown type ID string such as `record<...>` on a
pin must be checked, not assumed.

**Proposal.**

1. Add no new schema version. Records ship as additive 2.0 content: the optional `Records` list is omitted when empty,
   so every existing hash is unchanged (precedent: omitted approval and condition properties in schemas 1.4 and 1.5).
2. Each declaration carries `formatVersion` (integer, starting at 1). The reader rejects an unknown `formatVersion`,
   an unknown `record<...>` type ID, and any `core.record.*` node type it does not know, in validation, run admission,
   package import and passive playback, with a diagnostic naming the unsupported feature rather than "invalid".
3. Prove before accepting: characterization tests that feed a definition with an unknown type ID and node ID to the
   existing validator, run admission, SQLite and file loading, package import and playback of the current build, and
   record what each does. The Wait work found the assumed fail-closed behavior was false for events, so this must be
   measured first, not claimed.
4. Evidence for records uses new event payload shapes only inside existing event kinds, or a new kind named in
   `WorkflowWorkEvidence`, following the Decision 0081 rule. Do not add an `UnresolvedWorkKind` value.
5. If measurement shows an old reader silently degrades a record pin, add a minimum-reader marker to the definition (a
   required-capabilities list that older readers must reject when non-empty) as a deliberate, separately reviewed
   compatibility change. That is a policy departure from "no gate" and is not recommended unless the measurement
   demands it.

### P4. Migration and revision identity (PROPOSED)

Candidates: (a) integer revision in the type ID, as in the Direction; (b) content hash of the canonical declaration.

**Recommendation.** Keep `record<id@rev>` with a monotonic integer revision for authoring, and store the canonical
declaration content hash beside it as the identity checked wherever two workflows meet (workflow-call boundaries,
package import). The integer is for humans and ordering; the hash prevents two unrelated workflows that both say
`@3` from being treated as compatible. Within one workflow, ID plus revision is unique by construction.

Policy:

- Exact-revision-only compatibility: no implicit upgrade or conversion. Existing pins keep their revision.
- Field-ID tombstones are never reused; a revision bump is required for any add, remove, retype or default change.
- Migration is an explicit, validated, pure `record.migrate` node (or Studio action that rewrites pins into a new
  draft) generated from a field-ID mapping: carry over matching field IDs with identical types, require an explicit
  default for added fields, reject removed-or-retyped fields without an author-supplied conversion. It is not
  automatic, not part of the first slice, and published definitions are never rewritten (restoring or upgrading
  creates a new revision).
- Persisted values (for example variable checkpoints or recorded evidence) at an old revision are never reinterpreted;
  a checkpoint at a different revision is rejected, matching the Decision 0071 checkpoint rule.

Because revision-in-ID makes every field edit breaking, authoring must make "new revision" cheap (Studio rewrites all
pins in a draft atomically); without that the first slice stays unusable, which is the opponent's main objection and
is not resolved by this proposal.

### P5. Schema-validated `json` alternative (PROPOSED) and decision table

**Proposal (small).** Add an optional closed-object annotation to a `json` pin, variable or workflow parameter: a
bounded `JsonObjectShape` of field entries `{ fieldId, name, type }` where `type` is a primitive or
`array<primitive>`, all required, no extra keys, no null, depth 1, at most 32 fields. The wire type stays `json`
(so the 21 call sites and `AreCompatible` do not change); a shape is an additional validator constraint checked at
construction and at annotated boundaries. Add `core.object.get` selecting by `fieldId` and returning the typed
primitive. Values stay ordinary JSON text, canonicalized with the shared encoder (field-ID-sorted keys), so hashing
uses the same bytes. Shapes live on the pin or parameter in the workflow definition (option A of P1: nothing to
resolve). Renaming changes `name` only; the stored key is `fieldId`, which also gives rename-safety. No new type
family, no catalog entry, no dynamic-pin make node (an object is built with the existing JSON projection node, whose
output is checked against the shape).

Limits of this alternative: compatibility between two shaped `json` pins is a shape comparison rather than type-ID
equality, so exact-identity guarantees are weaker; revisions and migration do not exist (a different shape is a
different shape); redaction still needs P2's class rules; and nothing is "closed" at runtime outside annotated
boundaries because the value is still JSON.

| Criterion | Keep `json` | Shaped `json` (P5) | Records (this decision) |
|---|---|---|---|
| New type-ID family and catalog change | none | none | yes |
| Touches the ~21 `IsArrayType` sites | no | no | yes |
| Declaration resolution (P1) | none | none (inline on pin) | required |
| Rename-safe typed field access | no (pointer by key) | yes (by `fieldId`) | yes |
| Closed object, unknown fields rejected | no | yes at annotated boundaries only | yes everywhere |
| Exact-identity compatibility | n/a | shape equality, weaker | strong |
| Dynamic-pin `make` node | n/a | not needed (projection) | needed |
| Migration / revision story | n/a | none (shape is the contract) | required (P4) |
| Old reader without feature | works | unknown annotation ignored: constraint silently dropped unless gated (P3) | must fail closed (P3) |
| Canonical bytes reuse | n/a | shared encoder | shared encoder |
| Evidence/redaction (P2) | per JSON, none | needs P2 | needs P2 |
| Implementation risk | none | low to medium | high |

**Observation, not a decision.** An old reader ignoring an unknown pin annotation is the sharpest risk of the
alternative, since it would silently drop the closed-object guarantee while still running. The annotation therefore
needs the same P3 unknown-field rejection as records; that makes it cheaper than records but not free. The
recommendation of this proposal set is: evaluate shaped `json` first (it needs P3 and P2's public-only subset, but not
P1, P4 or the ~21-site audit); revisit records only if exact-identity types across workflow boundaries, a typed
`make` node, or migration prove necessary. Neither alternative is accepted, and both should go through a fresh
three-role review before any code.

## Shaped json first slice (2026-11-25)

Status: **implemented** (Core, runner, Studio inspector, tests, docs). Records (`record<id@rev>`, `core.record.make`, `core.record.get`) remain deferred pending P1-P4 and are untouched. The three-role adversarial review **ran on 2026-11-30** (proponent, opponent and adjudicator as distinct roles). Outcome: the Output carrier, the lenient-unshaped-source rule and canonical-form Output emission are accepted; the opponent's two real defects are fixed (B1, B2 below).

### Carrier chosen: Output (not workflow parameters or interface fields)

The Output node already carries `outputDataType`, is the single typed value a pinned child hands to its caller, and `WorkflowPorts` already derives a call's `out` pin from it. Workflow parameters are text scalars, and interface operations declare fields with their own `WorkflowInterfaceDataField` contract and signature hashing; both need a separate admission story and stay out. Function ports have no shape carrier either (see "Studio" below).

| Piece | Where | Behavior |
|---|---|---|
| `NodeDefinition.OutputShape` | `WorkflowDefinition.cs` | Optional `outputShape`, omitted when null so every existing definition hash is unchanged. Valid only on a schema 2.0 `core.output` with `outputDataType: "json"`; otherwise non-draftable `object.shape.unexpected`. Same `JsonObjectShape` type and well-formedness rules as `inputShape` (1-32 flat scalar fields, stable IDs). |
| Fail closed | `WorkflowJson` readers | Unmapped members are rejected, a missing `required` or an unknown field type (for example `record<x@1>`) is rejected on read; no schema or capability gate, for the same measured reason as the first slice. |
| Compatibility | `JsonObjectShapes.CheckCompatible` | Closed objects, so shapes must declare exactly the same field IDs with the same scalar types. Display names and declaration order are ignored. A source field that may be omitted cannot feed a target field that is required; the reverse is allowed. Error code `object.shape.incompatible` (draftable, never publishable). |
| Where it is checked | `WorkflowValidator` | (1) A shaped Output against the shape of its directly wired source; (2) a pinned `core.workflow-call`'s `in` wire against the child entry Input's `inputShape`. |
| Shape sources | `JsonObjectShapes.SourceShape` | The `out` pin of a shaped Input, or of a workflow call whose single child Output (schema 2.0) declares a shape. No other node, including JSON projection, merge and variables, guarantees a shape. |
| `core.object.get` over a call | validator, runner, `GraphEditing.ObjectGetFieldChoices` | The reader may now be wired to a shaped Input **or** to a call whose pinned child Output is shaped, so a parent reads typed fields by field ID across the call boundary. |
| Runtime at the Output | `WorkflowRunner` | A shaped Output validates its value and emits it in canonical form; a value that does not fit fails the run at the Output with the field-specific error. |
| Canonical form | `JsonObjectShapes.TryCanonicalize` | Keys ordered by ordinal field ID, scalars written by `WorkflowCanonicalValueEncoding` (round-trip `R` numbers, `-0` is `0`, uppercase `\uXXXX` escapes, no Unicode normalization, no whitespace). The 16,384-character cap applies to the canonical text, so a value that fits as input can still be rejected after escaping. |
| Pin integrity | existing | The child is embedded and pinned by `contentHash`; `outputShape` is part of the hashed definition, so editing a pinned child's shape breaks the pin instead of silently changing the parent. |
| Editing | `GraphEditing` | `SetOutputShapeFromSource` copies the wired source shape (so the Output is compatible by construction) and `RemoveOutputShape` clears it. `SetBoundaryType` and a post-edit pass drop an Output shape when the Output stops being json. |

### Conservative choices that need review

1. **Unshaped source into a shaped Output or a shaped child Input is allowed**, with the run-time check as the only guard. Rejecting it statically would invalidate definitions that were valid under the first slice (an unshaped parent calling a shaped child). Alternative: require a compatible shaped source everywhere a shape is declared.
2. **A shape does not propagate through other nodes.** Only direct wires from a shaped Input or a shaped call output carry a shape. A `core.json.project` or merge result is "json" and must pass the run-time check at a shaped Output. Alternative: a shape-preserving node set (variable get/set, branch merge).
3. **Output canonicalization changes the emitted text** (sorted keys, normalized numbers) for shaped Outputs only. Shaped Inputs still pass the caller's text through unchanged, so the first slice's behavior is untouched. Alternative: leave Output text as given.
4. **Compatibility ignores display names** but the names are in the hash, so a rename is a content change and a new revision, while wiring is unaffected.
5. **No migration.** A published parent keeps its pinned child revision, so changing a shaped Output's field type or removing a field affects nobody until a parent re-pins; the re-pinned parent gets `object.get.source` or `object.shape.incompatible` errors until its readers are updated. P4 is unchanged.
6. **Evidence and redaction (P2)** are unchanged: shaped values are ordinary typed data evidence with no class.

### Review outcome and lock-in

- **B1 (fixed):** `SourceShape` used `SingleOrDefault` over a pinned child's Outputs and threw for a hand-edited child with two or more. It now yields no shape unless exactly one Output exists, so the validator reports its normal diagnostics (`object.get.source` plus the call-contract hash mismatch) and the runner fails the node cleanly. Regression tests: `ShapedJsonBoundaryTests.A_pinned_child_with_two_outputs_...` and `ShapedJsonBoundaryRuntimeTests.Object_get_over_a_call_whose_child_has_two_outputs_...`.
- **B2 (fixed):** `SourceShape` also required nothing of the Output's `outputDataType`, though only a json Output is canonicalized at run time. A child Output is a shape source only when it is json. Regression test: `A_pinned_child_whose_string_output_carries_an_output_shape_is_not_a_shape_source`.
- **B3 (accepted, documented):** readers that predate this slice use `UnmappedMemberHandling.Disallow`, so any definition, package or journal that embeds a shaped child (`outputShape`) is rejected by them with a generic JSON error. This is fail-closed and intentional; a named older-reader diagnostic is deferred.
- **Not inherited by records:** the closed same-field-ID compatibility rule and the canonical ordinal-key text are contracts of shapes only. True records (P1-P4) may choose different compatibility (for example width or revision-based subtyping) and a different canonical encoding without breaking these.

### Studio

- The json Output inspector shows an **Output shape** section: the declared fields (read-only), **Use the connected shape** / **Replace with the connected shape** and **Remove output shape**. Fields are edited on the shaped Input, never on the Output, which keeps one place where field IDs are minted. The Get object field inspector accepts a call source. Covered by `ShapedJsonEditorRenderingTests` (server-side HTML render). **Not verified in a browser** (no Studio session was driven; focus, narrow layout and screen-reader behavior of the new controls are untested).
- **Function-port Studio editors were not changed.** A `core.object.get` label there would be inert: function graphs have no shape carrier on their input or output ports (`GraphFunctions` port rules), so the node cannot validate inside a function. Adding that needs function-port shapes first, which is outside this slice.

### Tests

`ShapedJsonBoundaryTests` (Core: validation, compatibility, call boundary, serialization and hash, canonical bytes, editing), `ShapedJsonBoundaryRuntimeTests` (AgentFramework: canonical output, rejection, 16 KiB cap, typed read across a call, child-input rejection), `ShapedJsonPersistenceTests` (package, file journal and SQLite with identical hashes for a parent over a shaped child), `ShapedJsonEditorRenderingTests` (inspector).

### What remains

Shapes on workflow parameters, variables, function ports and interface operation fields; nesting, arrays and `json` fields; shape-preserving nodes; a typed make node; migration; named older-reader diagnostic; the adversarial review. Records stay deferred.

## Function-port shapes: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of putting an optional `JsonObjectShape` on pure graph-function ports (`GraphFunctionPort`), which needs a new scalar `json` port type first.

**Outcome: build, but not yet. A small P3 comes first, then four gated increments.**

- Facts verified in code: function hashes are computed with `JsonSerializerDefaults.Web`, which writes nulls, and `GraphFunctionPort` is a positional record, so a plain `[JsonIgnore]` on a constructor parameter does nothing; a new member must be an init property (or `[property: JsonIgnore(WhenWritingNull)]`) so existing function hashes and pinned `ContentHash` values do not change. The shape types become permanent hash input once embedded, so their serialization is frozen by golden-byte tests. The agent function-tool path validates through the same `GraphFunctionJson.Validate`, so the new `allowJsonPorts` flag must default to false and never be passed there. `StudioProjectSourceArchive` import deserializes every file before creating the project, so one function an older reader cannot parse fails the whole import; catalogs that re-hash every function behave the same. `GraphFunctionEvaluationBudget.Record` charges only arrays, so scalar json is uncharged today.
- Rules fixed by the review: a `json` function port requires a shape (no bare json ports); compatibility is strict (an unshaped source is rejected at a shaped function input; deliberately stricter than workflow calls); a boundary node's type override must equal the port type and the shape comes only from the port; the port `shape` is frozen and records, if built, arrive as a new port type rather than by reinterpreting `shape`; agent function-tools, MCP projection and `WorkflowInterfaceCall` stay out of this slice; extraction from a selected subgraph refuses a shaped port until supported; json numbers reuse `WorkflowCanonicalValueEncoding`.
- Order: (0) **P3 minimum**, a named older-reader diagnostic ("requires newer reader: <feature>") instead of a generic JSON error, a capability marker derivable from content with no schema bump, and per-entry isolation in project-archive import and catalog listing so one unreadable function is reported by name and skipped; (1) the hash seam: the omit-when-null shape member with golden hash tests proving existing function hashes are unchanged, and package, file and SQLite round trips; (2) the Core contract (`json` port type, shape required, `object.shape` and `object.shape.unexpected`, `SourceShape` for function inputs, function output against its wired source, call pins as shape source and sink, agent-rejection test); (3) runtime validation on entry, canonical output and a per-canonical-byte budget branch; (4) Studio controls, verified in a browser.
- P3 is justified on its own: shaped Output already shipped with this gap, records depend on it, and it adds no product surface.

**Function-port shapes: hash seam implemented (2026-12-03, step 1).** `GraphFunctionPort` gains `JsonObjectShape? Shape` as an init property with `[JsonIgnore(WhenWritingNull)]`, so existing function hashes and pinned `ContentHash` values do not change. Golden hashes and canonical bytes for three representative functions (`text.append-suffix` v1, `array.contains` v1, `json.length` v2) are pinned in `GraphFunctionPortShapeSeamTests`, and package, file-journal and SQLite round trips keep the same `ContentHash` (`ShapedJsonPersistenceTests`). A plain positional nullable parameter would write `"shape":null` under the Web defaults and move every hash; a test probe demonstrates it. Until step 2 (the Core contract) lands, `GraphFunctionJson.Validate` rejects any shaped port with `graphFunction.port.shape.unsupported` at `graphFunction.definition.{inputs|outputs}.{id}.shape`, and the agent function-tools path rejects it too (`agent.graphFunctionTools`), so nothing user-visible ships. A pre-change strict reader (`UnmappedMemberHandling.Disallow`) fails closed on a shaped function, confirmed by a simulated old record. Limits: old-reader behaviour is simulated, not a real older build; catalogs and archive import still fail whole on an unreadable function until the P3 per-entry isolation lands.

**P3 minimum shipped (2026-12-03, step 0).** Core `ReaderFeatureRegistry` and `NewerReaderFeatureException` (code `reader.feature.unsupported`, message `requires newer reader: <feature>`) close B3's deferred "named older-reader diagnostic", but only for builds that ship a registry row for the feature. Rows today: `shaped-json-output` (`**.outputShape`) and `shaped-json-function-ports` (`**.inputs.*.shape`, `dataType=json`); a new feature is one row, and loaders route through `ReaderFeatureRegistry.Deserialize` (`WorkflowJson`, `WorkflowPackage`, the interface readers, graph-function and Studio asset readers). `WorkflowRequiredFeatures.Of(...)` derives a capability marker from content with no schema bump and no hash change. Studio archive import and function-catalog listing skip entries that fail with the named diagnostic and report them by path; any other unreadable entry stays fatal, and if an accepted entry references a skipped entry's id (any equal JSON string value, so coincidences also fail closed) the whole operation fails with a dangling-reference error. Writes stay strict. Limits: the diagnostic is exercised only through a scoped test row, not a real older binary; type-value markers feed `RequiredFeatures` only; journal and SQLite paths go through `WorkflowJson` but the named exception is untested there and callers that wrap `JsonException` may relabel it; the Studio import notice is untested in a browser. Function-port shapes must keep `GraphFunctionJson.Deserialize` going through the registry hook.

**Shaped-boundary Studio controls: browser verification (2026-12-03).** The shaped JSON Output and Input controls were driven in the real Studio in the built-in browser (dark and light themes, desktop widths and a 375 px viewport): add, rename, retype, Required, reorder and remove field; "Use the connected shape", Replace and Remove output shape; keyboard operation and focus; persistence across save and reload; no horizontal overflow at 375 px. One defect was found and fixed (focus fell to the page body after "Remove output shape"; regression test `Removing_an_output_shape_has_a_focus_target_that_survives_the_removed_button`). Still unverified: screen-reader announcements and contrast measurement (judged visually). Known cosmetic items left: the `object.shape.incompatible` problem text shows raw field IDs instead of display names; new fields get a counter-based default name that can disagree with their ID after reordering; the Run dialog pre-fills "Hello, workflows!" even when the Input declares a JSON shape (likely workflow-owned guidance).

**Function-port shapes: Core contract implemented (2026-12-03, step 2).** `GraphFunctionJson.Validate` gains `allowJsonPorts` (default false). The workflow validator passes it only on schema 2.0 function-call nodes, and the agent function-tools path never does; a test confirms a valid json-port function assigned to an agent fails with `agent.graphFunctionTools`. A scalar `json` port requires a shape (`graphFunction.port.json.shape-required`), and a shape is valid only on a json port (`object.shape.unexpected`, `object.shape`); this replaces `graphFunction.port.shape.unsupported`. A boundary node's type override must equal the port type, and no body node may carry its own shape (`graphFunction.node.shape.unexpected`). A shaped `FunctionInput` is a body shape source, so `core.object.get` is allowed in a function body behind the same gate; this closes the "Get object field label inert in function graphs" caveat. A shaped `FunctionOutput` must be wired from a shaped input with an exactly compatible shape (`object.shape.incompatible`, or `graphFunction.shape.source-required` for an unshaped source). At call sites, output pins of shaped ports are shape sources and input pins are sinks; an unshaped source into a shaped function input is rejected (`graphFunction.shape.source-required`), deliberately stricter than workflow calls. Extraction (`GraphFunctionExtraction`, `GraphTemplateExtraction`) refuses wires that carry or require a shape. Golden hash of the shaped passthrough fixture `order.passthrough` v1: `05ca5e4a74d4da9bda4ffe793a5d9806b3dcd2e0afb5ecd530b5c6ba4680b556`.

**Needs review: validate-OK but not runnable.** `GraphFunctionJson.Evaluate` refuses any function with a json port until step 3, so no unvalidated or uncharged json flows through the evaluator (`GraphFunctionEvaluationBudget` still charges only arrays). A workflow with a shaped function-call node therefore validates but fails when the node runs; Studio's library and function editor reject json ports because they never pass the gate, so authors cannot create one today. Rejecting at the validator instead would be a one-line change but would hide the call-site checks from tests. Step 3 (runtime) is the next piece. Limits: no runtime, Studio, MCP or `WorkflowInterfaceCall` support; `FunctionInput` is the only body shape source, so a shaped output can only be a direct passthrough of a shaped input.

**Function-port shapes: runtime implemented (2026-12-03, step 3).** `GraphFunctionJson.Evaluate` no longer refuses json ports. On entry a shaped json input is validated and canonicalized by `JsonObjectShapes.TryCanonicalize` (ordinal field-ID order, shared encoder, 16,384-character cap on the canonical text); the new `CanonicalizeJsonInput` is the single enforcement point and also feeds the workflow runner, so evidence records canonical text and equal values give equal evidence. A shaped output is canonicalized the same way. `core.object.get` inside a function body reads a typed scalar over a shaped `FunctionInput`, with the same semantics as the main runner. `GraphFunctionEvaluationBudget.Record` charges every retained canonical json text per UTF-8 byte against the 65,536 aggregate and fails with the existing budget error; a `JsonElement` item read from an `array<json>` stays uncharged because its array is already charged. The runner carries json as `JsonElement`; the function boundary converts to canonical text on the way in and parses back on the way out. This resolves "Needs review: validate-OK but not runnable": a workflow with a shaped function-call node now runs, and the call node fails cleanly on a bad value. Tests: `GraphFunctionJsonPortTests` (Core), `ShapedJsonFunctionRuntimeTests` (AgentFramework), and a file and SQLite evidence round trip in `ShapedJsonPersistenceTests`. Limits: field-specific entry errors are reachable only with a hand-built function value, because the validator and a shaped Input already guard a valid workflow (the runner test uses the 16 KiB-after-escaping case); agent tools still reject json ports; Studio authoring (step 4) is not done and no browser check exists for it.

**Function-port shapes: Studio authoring implemented (2026-12-03, step 4).** The function library page and the project-folder function editor offer a JSON object port type. Input ports use the same shape controls as a workflow Input, extracted into one shared Blazor component (`JsonObjectShapeEditor`); output ports copy the shape of the shaped input wired to them (`JsonObjectOutputShapeEditor`). Core adds `GraphFunctionShapeEditing`, the port-based counterpart of the Input helpers, which share `JsonObjectShapeFieldEditing`; a field read by a body `core.object.get` cannot be removed or retyped. Studio library, folder catalog, archive import and both editors validate with `allowJsonPorts`; agent tools and extraction still do not. Editing a shape saves a new version with a new hash, and the UI says pinned calls keep the old shape. At a call site the inspector shows port shapes read-only. **Added scope, needs review:** because shape compatibility is exact on generated field IDs, a workflow Input could not otherwise satisfy a shaped call, so `GraphEditing.SetInputShapeFromSink` plus a "Use the shape the connected call requires" button were added (it also works for shaped child-workflow Inputs), and `graphFunction.shape.source-required` became draftable so an unshaped Input wired to a shaped call can be held in a draft until it adopts the shape. Driven in the built-in browser (author, save, reload, call, run with output; dark and light on the function page, keyboard, 375 px on the function page). Defects fixed: a literal `PortId` attribute that rendered no editors, and a disabled button that hijacked the output-copy focus target, which corrects the earlier claim that Output focus survives removal when no source is wired. Remaining: screen-reader and contrast checks, the workflow editor at 375 px and in light theme with the adopt button, output-shape auto-sync after an input edit (a stale output shape is flagged `object.shape.incompatible` and must be re-copied), raw field IDs in problem text, a real older binary against a shaped function, and extraction, agent tools, MCP and interface calls (intentionally unsupported).

## Records and a shape library: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of whether to build true records now that shapes exist on Output nodes, Input nodes, function ports and call sites. The proponent argued for a narrow "shape library": a named, content-hashed `ShapeDeclaration` stored like graph functions, embedded copy-on-insert in the workflow's `Shapes` list, referenced from pins and ports as `shapeRef {id, hash}` and resolved to a plain shape at load, with a Studio "Update shape" action and a `shape-library` reader row. The opponent argued to defer records and reject even the narrow slice.

**Outcome: defer true records; do not build `shapeRef`; do not add a `shape-library` reader row. A Studio-only copy-on-insert shape template is allowed later, only on demand.**

- Reason `shapeRef` is rejected: resolution at load is invisible downstream only in memory. Writing the definition back either serializes `shapeRef`, giving each pin two wire forms for the same shape with a content hash that depends on the form, or re-inlines and changes bytes and hashes. It freezes an id and hash scheme (and a `Shapes` list) before the true-record design (P1 to P4) is settled, and the proponent's own claim that records "sit on this asset kind" ties the future record design to a contract chosen without it. Under the proponent's own compatibility rule (resolved shapes compared structurally, names and order ignored) the hash never decides anything, so it would be provenance data, not identity. The live link adds no new detection over the existing `object.shape.incompatible` and `object.get.source` diagnostics, and a published parent that pins a child revision never auto-updates.
- What stays: shapes remain inline, closed, structural and hash-frozen; P1 (declaration resolution), P2 (needs Decision 0075, itself REVISE) and P4 (migration and revision identity) stay unresolved and are not made easier by a library.
- A Studio-only template (save a shape as a project-folder asset, insert a copy into a pin) leaves no workflow-persisted trace and so no contract; build it only if users report repeated pasting.
- Ordering of other parity work: finish and land the For Each gate work, then Sequence inside a For Each and the For Each public-gate review, then nested and array shapes (cheaper extensions of the inline shape contract), then a typed `core.object.make` over an inline shape, then events (Decision 0080), which may move earlier if typed event payloads become the priority, then Waits.
- Reopen triggers: a shape change silently breaks a published parent and exact identity across a call boundary is needed; three or more real workflows duplicate the same shape; Decision 0075 is accepted (unblocks P2); events need shared typed payloads; users report repeated pasting (this triggers only the Studio-only template).
- Not verified by the adjudicator: it did not trace the consuming code in `WorkflowJsonObjectShape.cs`, `WorkflowValidator.cs`, `WorkflowRunner.cs` or `GraphFunctions.cs` in depth; the ruling rests on the decision text and the design logic.

## Array fields in shapes, nested shapes and a typed make node: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of extending the closed-object shape contract with array fields and nested objects, plus a typed `core.object.make`.

**Outcome: build increment A only (arrays of scalars) now; defer B (`core.object.make`) and C (nested objects and arrays of objects).**

- **Never encode arrays or nesting in the `type` string.** Verified: `IsFieldType` accepts only the four scalar type strings, so an older reader that loads `array<string>` in `type` fails `Validate`, `SourceShape` returns null, and the lenient "unshaped source into a shaped Output or child Input" rule accepts the value: fail-open. A new member fails closed under `UnmappedMemberHandling.Disallow`.
- **Representation (A):** `type: "array"` is the only new type string, accepted only by new readers, plus an init-only `[JsonIgnore(WhenWritingNull)] string? Element` on `JsonObjectFieldShape` (required when `type` is `array`, forbidden otherwise, one of the four scalars). Existing shapes serialize byte-identically (null omitted); golden bytes and hashes must stay green.
- **Reader row:** `shaped-json-array-fields` in the same commit as the member. Verified: `ReaderFeatureRegistry.Classify` builds path segments from `['x']` and `.name` only, so array indices are dropped and a new `element` member has the segments `inputShape/fields/element`; the proposed marker `**.fields.*.element` would not match, the working marker is `**.fields.element` (it matches because `element` is the last segment and the error message quotes `'element'`). There is no `inputShape` marker at all, so a shaped Input on an older reader without the new row fails generically; the diagnostic is named only on a build that carries the row. The first test must serialize a real shape, load it through a strict reader without the row, and assert the named exception.
- **Canonicalization and compatibility:** array written in order, each item through the shared scalar encoder, null items rejected, item cap 64, the 16 KiB cap on canonical text unchanged; compatibility requires equal `Type` and `Element`, with the optional-to-required rule unchanged. `core.object.get` of an array field emits the existing `array<T>` wire type, which the evaluation budget already charges; verify that array-typed get is wired in the validator and runner before shipping, otherwise ship array fields as pass-through only. Retyping a field between scalar and array, or changing its element type, is blocked while a get reads it (existing edit guard).
- **Studio:** the shared shape editor gains an element select, verified in the browser (keyboard, 375 px, both themes).
- **Deferred:** B `core.object.make` (a new shape source with dynamic pins and `TypeVersion` machinery; a missing required pin needs a validator diagnostic; the shape carrier must be a new `NodeDefinition` configuration, not `InputShape` or `OutputShape`; reader row via `**.type=core.object.make`), to be reviewed as its own slice over flat and scalar-array shapes; C nesting and arrays of objects (needs chained get with output-shape propagation, recursive compatibility, a recursion-aware edit guard, depth and total caps and a recursive editor; no dotted paths), reopened only when a real workflow needs nested objects.
- **Ordering:** A is the cheapest shape extension; B follows A; events (Decision 0080) are not blocked by A and may move ahead of B only if typed event payloads become the priority; Waits stay after both.
- Not verified: the reviewers and the adjudicator read code and did not run tests.

**Array fields in shapes: increment A implemented in Core, runner and persistence (2026-12-03).** `JsonObjectFieldShape` gains an init-only `[JsonPropertyName("element"), JsonIgnore(WhenWritingNull)] string? Element`, and `type: "array"` is the only new type string (`IsFieldType` is unchanged), so existing golden bytes and hashes are unchanged. `Validate` requires `element` on arrays (one of the four scalars) and forbids it elsewhere, under the existing `object.shape` code. The reader row `shaped-json-array-fields` with marker `**.fields.element` shipped in the same change; a test confirms a real serialized path `$.fields[0].element` matches, that an older strict record fails closed (generically without the row, `requires newer reader: shaped-json-array-fields` with it). Canonical form writes arrays in order through the shared scalar encoder; items are capped at 64, null items are rejected, and the 16,384-character cap on canonical text is unchanged (64 items of 200 `é` that fit as raw input are rejected after escape expansion). Compatibility requires equal `Type` and `Element`; the optional-to-required rule is unchanged. `core.object.get` of an array field emits the existing `array<T>` wire type with no new runtime code (the fallback of shipping pass-through only was not needed); its `dataType` is derived from the shape, `array<json>` is rejected with `object.get.configuration` and a mismatched type with `object.get.source`; the array flows into `ArrayLength`, `ArrayGet` and the other array nodes, and the evaluation budget charges the canonical text and the extracted array. Edit guards on workflow Input and function ports block a retype or element change while a get reads the field. New golden function hash `order.tags-passthrough`: `d027ae49760965a4f9d798a96e0d11505c59f11d00c46251eae2dd0d090f3c9a`. Behaviour change: the error text for an invalid get configuration now reads "Select a field ID and one scalar type (string, integer, number or boolean) or an array of one." Tests: `ShapedJsonArrayFieldTests` (Core, 55), `ShapedJsonArrayFieldRuntimeTests` (AgentFramework, 15), `ShapedJsonArrayPersistenceTests` (Hosting, 2). Remaining: a Studio element selector (the shape editors do not yet show `array` or an element control, so array fields are reachable only through the Core API), nested objects, arrays of objects, `core.object.make`, and a real older binary; old-reader behaviour is simulated with a strict pre-change record.

**Array fields in shapes: Studio authoring (2026-12-03, increment A completed).** The shared shape editor's Type select gains **List**, which shows an **Item type** select (text, integer, number, boolean); one `ChangeType` callback now carries `(FieldId, Type, Element)` and maps onto `GraphEditing.SetInputShapeFieldType` and `GraphFunctionShapeEditing.SetFieldType`. Switching to a list defaults the element to string (or keeps a valid one); switching to a scalar clears it; the Core guards (no retype or element change while a `core.object.get` reads the field) are unchanged and their refusals show without the C# `(Parameter ...)` suffix. Summaries and the call-site inspector read "list of string"; `core.object.get` offers list fields and derives `array<T>`. Defect found and fixed: the function library page and the project-folder function editor showed shape-edit refusals with the suffix; they now strip it through the public `ArgumentGuidance` (regression test `The_function_editor_shows_a_shape_refusal_without_the_argument_name_suffix`; the other ten new tests were written after the implementation). Driven in the built-in browser: an Input with a list field into Get object field into Array length into Output ran with input `{"name":"basket","tags":[4,5,6,7]}` and returned 4; the guard refusal showed and the select reverted; keyboard-only add, retype and remove; dark and light and 375 px with no overflow; the function library page (list field, dark and light). Not verified: screen readers, contrast, the call-site inspector and the function editor at 375 px in the browser, the function-page guard refusal in the browser, and the canvas node summary (read from code only). A Core guard makes the author pick the Get field before wiring Array length (`ReplaceNode` refuses a field change while a differently typed wire hangs off the Get). Remaining: nested objects, arrays of objects, `core.object.make`, and a real older binary.

## Typed `core.object.make`: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of building a typed `core.object.make` (the Make Struct equivalent) now that arrays of scalar fields are shipped and authorable.

**Outcome: defer again. Do not build it now.**

- Verified: `HasDynamicPins` already keeps dynamic-pin nodes out of insert-on-wire (`GraphEditing.cs` ~807), clipboard (`GraphClipboard.cs` ~150) and extraction (`GraphFunctionExtraction.cs` ~118), and the only dynamic-pin exemption is the same-type replace list that names `core.object.get`, so a make node could not be copied, pasted, extracted or inserted. `DynamicPinIdentityKind` is only metadata (`ObjectFieldType` is referenced only inside `WorkflowNodeContracts.cs`), so a new kind is cheap, but a per-node variable pin set needs its own policy for retype, remove, undo/redo and `TypeVersion` migration, which the single-pin `core.object.get` avoids. Authors can already build shaped objects with `core.json.project`, `core.json.merge`, `core.json.select_string` and text-template nodes; a shaped Output or shaped child Input checks the built value at run time, and the wire into it is checked at design time when the source is shaped. The earlier review table recorded make as "not needed (projection)", and no real workflow has shown a gap projection and shaped boundaries cannot catch. The function-body claim fails: the shaped `FunctionOutput` rules (`GraphFunctions.cs` ~279-285 and ~499) require a direct passthrough from a shaped input, and `CrossesShapedJson` (`GraphFunctionExtraction.cs` ~102) refuses shaped wires, so a make arm in `SourceShape` reaches into function validation, extraction and the evaluator together, well beyond the ~210 lines proposed. A make node would also be a third home for shapes (edit helpers, guards, reader rows, golden fixtures); hand-copied field ids are already patched from the consumer side by the "use the shape the connected call requires" button.
- **Reopen trigger:** a real workflow (an in-repo sample or a user project) hits a construct-site mismatch that today surfaces only at run time through a shaped Output or shaped child Input, and the failure is demonstrated as costly (for example a missing or mistyped field found late on a slow or expensive path). Record the workflow and the failing step in this document before building.
- **If built later (adopted minimum):** workflow graphs only, function bodies refused with a named validator code; scalar and scalar-array fields only; pins keyed by field id with a new `ObjectShape` identity kind; make is a `SourceShape` source in the workflow overload only; a new `NodeDefinition.ObjectMake` configuration member omitted when null; one `GraphEditing` helper that refuses retype or remove while a wire is attached; a validator code for a missing required pin that is draftable and never publishable; clipboard and extraction refuse it with a message; reader rows in order (the `core.object.make` node row first, so an older reader reports `node.unsupported` naming the feature, then the configuration-member row); a regression matrix (validator, evaluator with canonical output equal to what get reads back, shape edit guards, older-reader fail-closed, golden fixtures); order: Core contract and validator, evaluator, editing guards, reader rows, Studio last.
- Not verified: the reviewers and the adjudicator read code and did not run tests.

## Older-reader behaviour verified against real older builds (2026-12-03)

Until now every older-reader claim in this decision was exercised only with a simulated strict pre-change record. A scratch harness exported five real earlier trees (`git archive` of the state before shaped Output, before the reader registry, before the `for-each` row, before array fields, and before For Each existed), built Core and Hosting for each, and loaded newer content generated by the current tree: shaped Output and shaped Input workflows, packages and drafts, a function with a shaped json port, array-field shapes, a For Each plus Break workflow, and File and SQLite run histories. Studio and Blazor were not built or run, and only the File and SQLite run stores were exercised.

**Confirmed:** an array field (`type: "array"` plus `element`) fails closed in every real older reader: strict workflow, package, draft and function loaders reject the unmapped `element` (or, for a function port, `shape`) with a generic `JsonException` naming the member, and the run stores reject by content-hash mismatch. Even the discouraged `array<string>` encoding in the `type` string was rejected at load by shape validation (`object.shape`, unsupported type) in every tree, so the fail-open the earlier review warned about could not be reproduced for a workflow Input (a route through a separately validated child was not tested). An older build that predates For Each reports `node.unsupported` for the node types on a workflow or package. A build without the registry row (C, D) gives the generic error for array fields, as predicted; the named "requires newer reader" message was never observed from a real older binary, because no shipped build carried a row without also understanding the feature.

**Corrections to earlier text:**
- B3 and the "P3 minimum shipped" note say a journal embedding a shaped child is rejected "with a generic JSON error" and that the named exception is "untested" on the journal and SQLite paths. Real behaviour: `FileRunJournal` and `SqliteWorkflowRunStore` read run headers with lenient options, silently drop the unmapped member, and fail only because the recomputed content hash no longer matches (`InvalidDataException: Run header identity/content mismatch`). They fail closed, but through the hash, so the named diagnostic cannot occur on those paths. Safety depends on `MatchesHash` staying in `RunStoreRecords.Validate` and in the HTTP run observer; keep a test.
- The requirement that an older reader "fail closed in passive playback" holds only for content the older reader cannot round-trip. An unknown node type string round-trips and passes the hash check, so a type-value feature (For Each, or a future make node) is not protected in run histories: validation of definitions and packages fails closed with `node.unsupported`, but an older build's run-history read does not validate the definition (the Blazor viewer is keyed on node-type strings and, from source reading only, likely displays unknown nodes). This is not fail-open for execution (an older build never runs a journal) but it is a history displayed as valid. Any future record-type or make-node decision must not rely on passive-playback rejection.
- Operational hazard: one newer-format run makes `FileRunJournal.List()` throw for the whole directory on every build tested while per-run `Get` of other runs still works, so an older Studio or host pointed at a shared run directory loses its run list. Older binaries cannot be fixed; the current tree gets a resilient listing (separate change).
- Unknown event kinds (Decision 0081) were not re-exercised because no new event kinds exist between these builds and the current tree.

**Resilient run listing (2026-12-03).** The operational hazard found by the real older-build check (one newer-format run makes `FileRunJournal.List()` throw for the whole directory) is addressed in the current tree by an optional capability, not by weakening any read. `IReadableWorkflowRunStore.ListReadable()` (Hosting; a `ListReadable` extension wraps `List()` for stores without it) is implemented by `FileRunJournal` and `SqliteWorkflowRunStore` and returns the readable runs plus skipped entries (run id or file name, a short reason, no payload); only per-run read failures (invalid data, JSON, IO, format) are skipped, with the hash mismatch reported as "content hash mismatch: the run was written in a newer format" and the rest as "unreadable", and any other exception still propagates. Strict `List()`, `Get`, `MatchesHash` and validation are unchanged, and `Get` of an unreadable run still throws. Display consumers use it and show a plain notice ("N runs could not be read by this build (they may have been written by a newer version)", no identifiers): `LocalWorkflowRuntime.ListReadableRunsAsync`, `PublishedWorkflowClient`, `JournalRunObserver`, a new `GET <prefix>/runs/readable` observation route with `HttpWorkflowRunObserver.ListReadableRunsAsync`, Studio run history and the observation panel. Tests: `ResilientRunListingTests` (Hosting, 8; written after the implementation, so no red run was observed, only a compile failure for the missing API). Still strict and therefore still failing on an unreadable run: the startup `MarkUnfinishedAsInterrupted` pass (a follow-up change addresses it), the Studio `/api/runs` and `WorkflowEndpoints` `/runs` JSON routes, and the legacy `/observation/runs` route; SQLite `Open()` and schema-version failures are not skipped; the UI shows only the count, not a per-run list; custom `IWorkflowClient` or observer implementations get the notice only if they implement the new optional interfaces. Not browser-inspected (HTML render tests only).

**Startup and list routes tolerate unreadable runs (2026-12-03).** Startup and shutdown interruption must not depend on every stored run being readable, or one newer-format run stops the host from starting. `MarkUnfinishedAsInterrupted` (both overloads) now uses `ListReadable()`: it interrupts the readable non-terminal runs, never appends to a run it cannot interpret, and returns the skipped count; `LocalWorkflowRuntime` logs one warning with that count (no run identifiers) at start and at stop instead of failing, and non-read errors still propagate. The Studio `/api/runs`, the project-scoped `/api/projects/{projectId}/runs` and the legacy observation `/runs` routes keep their plain-array bodies, return readable runs only, and add an `X-Skipped-Runs: N` header whenever the backing client or observer supports resilient listing (including when the count is 0); a custom client or observer without the capability keeps the strict all-or-nothing list and sends no header, `GET <prefix>/runs/readable` still names the skipped entries, and `HttpWorkflowRunObserver.ListRunsAsync` ignores the header. Rejected alternatives: wrapping the body in an object (breaks existing clients) and failing closed on startup (turns one newer run into an outage). Reads stay fail-closed (`Get`, `List()`, `MatchesHash`, validation unchanged). A pre-existing omission was fixed: `LocalWorkflowRuntime` did not declare `IWorkflowRunListingClient`, so anything resolving `IWorkflowClient` to it fell back to strict listing. Tests (Hosting, added to `ResilientRunListingTests`; six failed before the fix with `Run header identity/content mismatch`, the helper test was written after the helper): startup interruption on File and SQLite leaves the unreadable run's bytes untouched, runtime start and stop warn without identifiers, the project-scoped and legacy routes keep their array shape and send the header. Limits: `/api/runs` in `Program.cs` is tested through the shared helper (top-level `Program` is not hostable from the test projects); the ASP.NET route tests use the File store; a newer-format run stays "running" forever on a build that cannot read it, with the warning as the only signal.

**Measured accessibility audit of the shaped-JSON editors (2026-12-03).** The earlier "judged visually" caveats were replaced by a scripted measurement (Dark Modern and Light Modern at 1366 and 375 px; a reusable audit script drives it: text and placeholder contrast with exact alpha and ancestor compositing, non-text contrast, 24 px target size with the spacing exception, focus indicators after a real Tab, accessible names including raw-ID and label-in-name checks, ARIA sanity, reflow). Covered: the shaped JSON editors on the workflow Input and Output, the function-port editors, call-site shape lists, and the function library and project function editor. Failures found and fixed: control borders at about 2.3:1 in Dark and 2.9:1 in Light (now about 3.1 to 4.0:1 through the control-border token); weak selected-row focus ring; Light-theme link, badge and status text at 1.06 to 4.4:1 (an undefined text token fallback and several accent colours); placeholders at 3.9:1 and 4.2:1; splitters, links and function-form fields below 24 px; heading order h3 to h5; `aria-label` on generic elements (now `role="group"`); raw `field-...` IDs in shape-editor control names (now "Type, field 2 Order tags") and a "Move up" name not contained in its accessible name. Measured behaviour: no horizontal overflow at 375 px, a logical 40-Tab walk through the shape editor with no trap, Escape closes the wire menu, the disabled action's `aria-describedby` reaches its reason text, and focus stays in the editor after Remove. Tests: `ShapedEditorAccessibleNamesTests` and updated names in three render-test files (eight failed against the old Razor; the heading-order and Sequence-output name tests were added after the change). Still open: names that carry generated node ids and are pinned by smoke scripts or Hosting tests ("Move node <id>", "Inspect node <id>", "Inspect run <guid>", "View events for <id>", run-viewer chips, "Array element type for <id>", which needs a coordinated smoke-script and test change); the 375 px canvas collapses to about 2 px tall while the node library is open; the splitter hit area under the wire-menu popover; `fieldset` wrappers without a legend. Not verified: screen-reader announcements (status and alert wording, live-region behaviour, focus return from the wire menu), speech-input behaviour, forced-colors and High Contrast themes, the other ten themes, keyboard creation of wires (still pointer-only), and real-device touch targets.

## Keyboard wire creation: review outcome (2026-12-03)

Three-role review (proponent, opponent, adjudicator as separate clean-context agents) of creating wires without a pointer, the gap listed as "pointer-only" in the accessibility notes.

**Outcome: a node-menu "Connect pin…" dialog first; sockets stay spans; per-pin buttons, roving tabindex, key chords, a panel Connections editor and "Add node and connect" are deferred.**

- Verified: the pin hint `<p role="status" data-pin-hint hidden>` in `WorkflowGraphCanvas.razor` (~24) is never announced, because the `hidden` attribute removes it from the accessibility tree, Blazor never binds it, JS sets it hidden on drag start (`graphCanvas.js` ~479) and only a drop on a node body unhides it (~583). "Connection updated." and every `ConnectPins` error message are therefore silent today, which is a stand-alone defect. The wire routing panel only selects among EXISTING wires, so a creation editor there would be new UI. The node menu is a host-supplied `ContextMenu` popover (`WorkflowEditor.razor` ~45-119) that already hosts actions and takes a "Connect pin…" item as a Razor addition with native selects, no JS and no socket buttons. `ConnectExplicitPins` (`GraphEditing.cs` ~857) mutates the target before validating (an Output node's data type follows its source), checks only kind and exact type, and has no cycle or self-connection check (the legacy branch has a self check), so a "compatible" list must not imply "valid", and a replacement can silently remove a wire.
- Order: (1) fix the live region as its own change: a permanent visually-hidden `role="status"` that is never `hidden`, the visible drag hint kept separate, with a regression test that `ConnectPins` success and failure text land in it; (2) Core: one `TryResolve(definition, source, target)` shared by `ConnectPins` and a new `CompatibleTargets` (each result carries kind, exact type, a self/cycle flag and a "replaces" description; the missing self-connect check is added or its absence documented); (3) the dialog: two native selects (Source pin, Target pin) and a Connect button, the target select listing all kind- and type-matched pins with risky ones labelled ("Creates a loop", "Replaces wire from X") and never filtered out, committing through the existing `ConnectPins` to `Edit` to `CommitEdit` path so undo comes free; (4) announcements in the live region: "Connected A.out to B.in. Replaced wire from C.out." (the replaced-wire part is mandatory whenever a wire was removed or moved), "Undid connection." on undo, the exception message on failure, with focus restored by a data attribute after the re-render.
- Naming rule for nodes in lists: "<display name> (<type label>)", with a stable ordinal ordered by canvas position then id ("Uppercase 2") when several nodes share a name, computed from that ordering and not from list position; never GUIDs; pins by display name.
- Bar before the docs may drop "pointer-only": a keyboard-only run that builds Input to Uppercase to Output and a For Each region, uses Ctrl+Z and confirms the result with a re-run; live-region output verified in the real browser DOM (a screen reader was not exercised unless stated, and the docs must then say so); the accessibility audit re-run; docs state the exact scope: connecting works through the node menu, and per-pin keyboard focus is still not available.

**Core `CompatibleTargets` implemented (2026-12-03, keyboard wire creation step 2).** `GraphEditing.CompatibleTargets(definition, pin)` (new `GraphEditing.PinResolution.cs`; `GraphEditing` is now partial) is the pure Core source of truth for what a pin can connect to. It shares one resolver, `ResolvePins`, and one predicate, `IsCompatible` (both pins exist, same kind, exactly equal data type), with `ConnectPins`: the legacy branch and `ConnectExplicitPins` call them, and the three removal rules (legacy, data, execution) moved into shared `Replaced*ConnectionIds` helpers, so the offered targets equal the accepted connections by construction and error messages and behaviour are unchanged. Each result carries node id, port id, display name, kind, direction, data type (for an Output data input, the type it would adopt), `IsOccupied`, `ReplacedConnectionIds` (an array, because one connect can remove two wires: one from the occupied target pin and one from the source pin) and `WouldCreateCycle` (the target node reaches the source node over the same channel's remaining edges, self-connection included; this mirrors `ConnectPins`, not the validator, so cyclic drafts are listed flagged and never hidden). The explicit path has no self-connect check, so same-node pins are listed with the cycle flag; legacy schemas exclude them as `ConnectPins` does. Ports are resolved once per node through a per-call cache; the enumerator never calls `ConnectPins` per candidate. Tests: `CompatibleTargetsTests` (14): a property test over five fixtures (linear 1.23, branch 1.26 with Output/Terminate/BooleanBranch alternatives, unified 2.0 with shaped json, `array<string>` and ObjectGet, direct-MCP pins, legacy 1.0) comparing the enumerated set with what a real `ConnectPins` call accepts (accept means no `ArgumentException`), plus the removed ids and the cycle flag against an independent DFS, and seven targeted tests. It was not strictly test-first (the API did not exist). Mutation checks: dropping the shared type check, the replaced-id reporting, the legacy self-connection rule and the shared execution-alternative rule were each caught; removing the kind check was not, because it is an equivalent mutant (execution pins have a null data type, data pins do not), so the kind check is redundant today but harmless. Not covered: dynamic function-call pins have no fixture (MCP `McpInputPorts` pins are covered and everything goes through the same `WorkflowPorts.Explicit`); pins are resolved without live MCP discovery metadata, exactly as `ConnectPins` does.

**Connection live region fixed (2026-12-03, keyboard wire creation step 1).** The pin-result message was never announced because its `<p role="status" data-pin-hint hidden>` was hidden from the accessibility tree. The visible drag hint is now a separate `aria-hidden` element (it keeps `data-pin-hint`; graphCanvas.js is its only consumer), and two permanent visually-hidden regions (`.vaw-visually-hidden`, 1x1 px, no layout shift) carry results: `role="status"` with `aria-live="polite"` and `aria-atomic` (`data-connection-status`) for success and disconnect, and `role="alert"` (`data-connection-alert`) for failures, which clears the status text and is cleared by the next success. Each message renders inside a span keyed by a per-announcement sequence number, so an identical repeat replaces the DOM node and is announced again (verified with a MutationObserver: two identical "Connected Uppercase out to Reverse in." drags each logged an added text node). Messages use node display labels (`Title(id)`) and port display names, never GUIDs, and failures go through `IssueLocation.Humanize(ArgumentGuidance.Of(ex))`. Disconnect is announced from both the panel button and the context menu. **Defect found and fixed:** `WorkflowEditor`'s callbacks went through `Edit()`, which catches `ArgumentException` itself and only sets the editor's error banner, so the canvas never saw a refused edit and an unconditional "Connected" announcement would have been false; `ConnectFromCanvas` and `DisconnectFromCanvas` now rethrow the rejection to the canvas. Tests: four in `GraphCanvasRenderingTests` (regions permanent and not hidden, success and failure text with labels, repeat re-announcement, disconnect without ids), written after the implementation; there is no editor-level test of the two new callbacks (browser only). Verified in the real Studio: a pointer drag, a repeated drag, a failing drag (a spoofed socket id) announced through the alert region, and Disconnect. Not verified: any screen reader (DOM mutations only), the Playwright smoke scripts (Playwright is not installed here), dark and light comparison. Known limit: a failed editor connect is announced twice (the new alert region and the editor's existing `role="alert"` banner). Connecting remains pointer-only until the node-menu dialog ships.

**Keyboard "Connect pin…" dialog implemented (2026-12-03, keyboard wire creation steps 3 and 4).** A "Connect pin…" item is the first item in a node's context menu (Shift+F10 or the ContextMenu key; absent when the editor is read-only or disabled) and opens a modal `<dialog>` through the shared `ModalDialogBridge` with two native selects, Source pin and Target pin, and a Connect button; focus lands on the Source pin select, Escape or Cancel returns focus to the node through a `data-drag-node` attribute. The Target pin select lists every pin `GraphEditing.CompatibleTargets` returns, in both directions and never filtered, with risky ones labelled in the option text (for example `Uppercase 1 · in — Replaces wire from Input out; Creates a loop`). Naming is `Name (Type)` with the type dropped when it only repeats the name, and nodes sharing a name get an ordinal ordered by canvas position then id; no ids appear in any text. Commit goes through the existing `ConnectFromCanvas` to `Edit` to `CommitEdit` path, so the result equals the pointer path's `GraphEditing.ConnectPins` apart from generated link ids (tested). Announcements in the existing live regions: "Connected A out to B in. Replaced wire from C out." (the replaced part is always present when a wire is removed or moved; a move reads "Moved wire from X; it no longer goes to Y"), "Undid connection." on undo, and refusals inside the dialog and in the alert region. Undo is announced only for connections made in the current session, detected by definition reference equality in the designer's undo history; after a page reload an undo is silent and there is no neutral fallback. The dialog also lists the wires on the chosen pin with a Disconnect button each (unit-tested, seen but not pressed in the browser). Decided in the browser: Connect stays enabled and shows "Choose a target pin first." (a disabled button leaves the Tab order, so a quick Tab, Tab, Enter once landed on Cancel and closed the dialog); the existing-wires block sits below the footer to avoid extra Tab stops; the chosen target's risk is repeated in full below the select ("Check before connecting: …") because a narrow select clips the end of an option. Driven in the real Studio with real key presses (Shift+F10, Shift+Tab, Tab, arrows, Return, Escape, Ctrl+Z, Ctrl+Y; focusing a node was done with JS `.focus()` as a stand-in for Tabbing): Input to Uppercase to Output with data and execution wires, Save and Run (output "HELLO, WORKFLOWS!"), then an Insert For each region from the wire actions, a second Uppercase wired from the For each's item output, undo, redo and a re-run (30 events, completed). Live-region text read after each step; the loop target showed the risk label. The audit script found zero failures with the dialog open in Dark Modern and Light Modern at desktop width and 375 px after fixes: the help text inside the Target label (label-in-name), the shared `.vaw-dialog-close` squashed to 20 px (now `flex: none`, which changes every dialog's close button), and edge contrast of the close and primary buttons (fixed for this dialog only). Tests: `ConnectPinDialogTests` (16, written after the implementation; checked by mutation: dropping the replaced-wire text failed two tests, breaking the undo reference failed the undo test, and removing the last-connection assignment only produced a compile error); `HtmlRenderer` never runs `OnAfterRenderAsync`, so the undo test calls `AfterConnectPinRenderAsync` by reflection. **The verification bar is met except for a screen reader**, which was never used; the user guide says so and says that pins are not individually focusable. Not verified: any screen reader, pressing Disconnect in the browser, a refusal inside the dialog in the browser, a long-latency circuit, the Playwright smoke scripts (not installed), and one transient "The workflow interface could not be displayed" error boundary (a JSException right after starting a run, not reproduced and cause unknown, probably not connection-related). Not done: per-pin focus, roving tabindex, key chords, a panel Connections editor, "Add node and connect"; the "Move node …" aria-labels still carry generated ids.

**Theme audit across all twelve Studio themes (2026-12-03).** The same scripted audit as the earlier measured audit ran over every theme in the picker at 1366 and 375 px on 15 states, now including the Connect pin dialog and the ChildExtractionDialog, with a real Tab keypress before each snapshot so focus indicators are measured (a first run without it was discarded: every focus check was a false positive). Before: VS Code Dark+, Nord, Monokai, GitHub Dark and Dracula had control borders at 1.8 to 2.9:1; Solarized Dark had muted, accent, success, warning, error and code text at 2.8 to 4.2:1; Nord, Dracula and Monokai had danger-button text at 2.5 to 4.4:1 and Nord muted, accent, success and error text below 4.5:1; GitHub Light accent text was at 4.45:1; Neon Glow and Retro Drive had a translucent glow on the project filter input that measured as a weak focus ring. Dark Modern, Light Modern and High Contrast had no failures. Fixes are token changes in lightness only (hue and saturation kept; Solarized and Nord error and accent text are noticeably paler to reach 4.5:1), a zero-specificity default 1px control-border for fields that had no dedicated rule (it removes the native-border fallback in every theme), and a real outline on the project filter wrapper with the input glow removed; files `studio.css` and `studio-theme-polish.css`. After: zero contrast, boundary and focus failures in every theme at both widths. Regression test: `StudioThemeContrastTests` (Studio) reads the custom properties of every theme in the picker, checks that the picker list and `studioTheme.js` agree, and computes WCAG ratios for text, muted, accent, success, warning, error and code against canvas, surface and control backgrounds at 4.5:1 and control-border and focus at 3:1 for both the `--vaw-color-*` and `--vaw-graph-color-*` families; restoring the old Dracula control-border makes it fail at 2.82:1, matching the browser measurement. It does not see translucent layers, glows or component-level colours; the rendered audit does. The audit seeded one extra workflow for the extraction dialog, whose Sequence outputs were unconnected (the API rejected the connected variant), so that dialog showed its default state. **Forced colours:** the CSS already had `forced-colors` blocks for the graph background, wire stroke, pressed node outline, tooltip and box-shadow stripping; the gap was selected and active cues built from box-shadow underlines or colour-only changes, which vanish or collapse in that mode. New `@media (forced-colors: active)` blocks (end of `studio-theme-polish.css` and `workflow.css`) give them a `Highlight` outline: nav, activity bar, document, file, inspector and bottom-tray tabs, explorer and tree selection, run-table selection, canvas mode and history and breakpoint toggles, the selected node, the multi-select outline, selected-wire and hover stroke, the socket drop target, the selection box, minimap selection and viewport, and splitter outline and focus. **This came from CSS review only: the browser pane has no forced-colours emulation, so none of it has been rendered.** Still failing and theme-independent: splitter target size (`.vaw-pane-resizer`, 8 px) in dialog and context-menu states, and the 375 px canvas collapse to about 2 px tall with the node library open. Still unmeasured: translucent and glow composites beyond what the script composites, any screen reader, speech input, real forced-colours rendering, and real-device touch targets.

**375 px canvas collapse and splitter targets (2026-12-03).** Cause: Studio sets `container-type: normal` on the IDE designer, so the container query in `workflow.css` that hides the side splitters at narrow widths never matched in Studio; at 375 px the library splitter stayed `display: block` and took a grid row, which received the second template row (`minmax(11rem, 1.3fr)`), leaving the canvas in the third, auto-sized row at 2 px (144 px with only the inspector open). Fix: one token-free block appended to `studio-theme-polish.css`. `@media (max-height: 30rem), (max-width: 42rem)` makes the designer and the run viewer scroll vertically, stops the editor chain dividing a fixed height, sets the workspace grid row to 15rem and gives the canvas `min-block-size: 15rem`; `@media (max-width: 42rem)` also stacks library, canvas and inspector in one column, hides the side splitters, sets the canvas to `max(15rem, 45dvh)` and caps the library (12rem) and inspector (20rem). DOM and Tab order are unchanged and desktop is untouched by construction (both queries are gated; 1366 measured: canvas 763x295, inspector splitter 8 px). Canvas height before and after: 375x812 with only the inspector 144 to 365 px; library open 2 to 365 px; library, inspector and tray open 2 to 365 px; 812x375 without or with the library 2 to 240 px (with both panels open the canvas is 240 px tall but only 210 px wide, the existing column layout). Splitters: the 24 px `::after` hit area already existed in `workflow.css` and was not changed; the 375 px target-size failure was the library splitter (now hidden at phone width), and the rest were audit artifacts (the popover covering the probe point at the splitter centre, splitters inert under a modal dialog, controls off-screen in a scrolling layout), so the audit script was corrected (probe from the nearest uncovered point, report `target-size-inert-by-modal`, scroll small controls into view before hit-testing). Result: zero target-size failures in Dark Modern and Light Modern at 1366x768 and 375x812 in the base, library-open, node-menu and Connect pin dialog states. Driven in the browser: a pointer drag from the extended hit area resized the inspector from 304 to 379 px, ArrowRight three times on the focused splitter widened it from 379 to 427 px, "Hide node library" still works, Shift+F10 and "Connect pin…" still open. Tests: `StudioResponsiveLayoutCssTests` (3 CSS-contract tests over the shipped CSS text, not rendered geometry; with the block removed two fail, the third pins the existing hit-area rules). Open and unverified: Light Modern at 812x375 with the node-menu popover open still reports the inspector splitter (8x240), probably covered by the 480 px popover but not checked; the run viewer at phone size (the same rules apply but no run could be produced); the project-folder editor (its own 13rem canvas minimum, not measured); fullscreen mode, widths between 42rem and 62rem, real touch scrolling (the canvas has `touch-action: none`), large graphs, forced colours, and the Playwright smoke scripts.
