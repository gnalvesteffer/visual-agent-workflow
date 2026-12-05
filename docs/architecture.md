# Implemented architecture

## Current workflow authoring contract

New workflows use schema `2.0`. One node library exposes the implemented node
families without feature promotions or graph previews. Current validation
checks node configuration, typed pins, required arguments, cardinality,
reachability, bounded control regions, and execution paths. Sequence plans
derive their existing bounded path contract from the nodes in the graph;
static parallel and collaboration plans derive their branch and phase shape
from persisted configuration. MCP grants, exact approvals, provider contracts,
resource limits, and immutable run identity remain host/runtime checks.

Unified schema 2.0 directly routes parallel arrivals to the activation-aware
Join executor. Core validates arbitrary finite-depth nested Fork/Join regions
with unique parent-branch ownership. Before branch dispatch, each Fork records
a versioned admission event with its matching Join, expected branches, and
parent lineage. Each accepted Join arrival remains a separate versioned event
containing the Fork activation, branch, and root-to-leaf lineage. Core
reconstructs zero/partial arrivals and Join lifecycle passively, keeping run
terminal status separate; the run inspector displays that evidence at the
selected history prefix without execution. File/SQLite reopen tests cover
success, failure, and cancellation. Package compatibility and editing existing
regions remain in progress. In schema 2.0, Join completion waits until Agent
Framework has delivered every message to that Join executor in the current
superstep. This prevents a duplicate already delivered in that batch from
losing a race to the final unique arrival. It is a receiver-batch boundary,
not accounting for active descendant work that could later reach the Join;
that broader admission guarantee remains open. See [Decision
0076](decisions/0076-nested-fork-join-composition.md).

The unified schema supports activation-only loops, explicit variable-based
loops, and the legacy loop-carried string topology. Normalization of schema
1.17–1.22 preserves the latter's data feedback edge and adds explicit
activation edges only for a linear body of pure uppercase/reverse transforms.
Runtime input selection is iteration-aware; effectful historical loop bodies
are not silently converted. Failed normalization returns validator issue codes,
graph paths, and full messages rather than only a generic conversion failure;
it returns no target draft or provenance, and the immutable source remains
unchanged.

Legacy conditional schemas 1.4–1.22 also normalize when they contain one
Condition, at most one Merge, disjoint pure-text arms, and unambiguous
pure-text paths before the condition. When the arms terminate directly at
Output, normalization inserts one deterministic Merge and retargets their
terminal data edges to it, because current runtime data selection is
route-aware at Merge. Existing Merge graphs retain their data edges. In both
forms, normalization derives explicit execution edges and leaves the source
revision unchanged; runtime evaluates only the selected arm. Other legacy
control-flow shapes remain diagnostic-only.

Historical 1.x validators and execution paths remain for stored revisions.
Editor normalization creates a separate current draft and preserves the
source; package and reuse operations preserve current schema identity and
pinned dependencies. See [Decision 0060](decisions/0060-unified-authoring-schema.md).

Workflow interfaces have portable versioned contracts and bounded named-field
codecs in Core. Schema 2.0 interface-call nodes execute one exact embedded
child revision through the nested workflow runner, with typed field pins,
package/dependency identity, host-grant enforcement, and nested playback
evidence. Catalog-backed Studio projects persist immutable interface and
implementation revisions and source snapshots preserve them; folder projects
index `.interface` and `.implementation` files under manifest 1.3. Studio uses
one storage-neutral authoring form with distinct catalog and folder adapters.
Folder writes retain manifest-hash conflict checks; catalog writes serialize
by canonical asset path within the Studio process and reload before immutable
duplicate checks. Catalog bindings select exact published
workflow revisions, and graph calls embed the selected implementation revision
instead of performing mutable project-catalog lookup at runtime. The Workflow interfaces panel offers an explicit advisory project audit for missing, same-version drifted, or ambiguous interface and implementation assets. It follows bounded nested calls and links findings to the owning workflow; newer revisions alone are not drift, and findings do not change validation or execution. Package closure and cross-project packaging remain unfinished. See [Decision 0063](decisions/0063-workflow-interface-contract-foundation.md)
and [Decision 0064](decisions/0064-workflow-interface-asset-storage.md).

The engine and designer are independently consumable libraries; Studio is their optional IDE and development composition. User-owned service hosting is a first-class product goal, with direct execution APIs and a local hosting helper already available; a production SDK and stable package distribution remain planned. See [service integration](service-integration.md).

The Studio is a .NET 10 Interactive Server development host that composes embeddable Blazor components, local project-scoped authoring catalogs, a background run queue, Microsoft Agent Framework adapters, and a node-scoped MCP broker. Execution belongs to the backend. A browser edits definitions and observes recorded evidence; closing it does not cancel a run. Studio project workspaces are single-operator; Git is the intended source-control mechanism, with no simultaneous editing or in-app Git client. Current SQLite/JSON project catalogs are transitional; the target is ordinary portable folders with ignored `.vaw/` local metadata and immutable run/package snapshots kept outside canonical source.

This page describes shipped code. The broader [product design](design.md) includes planned project bundles, Git-friendly project serialization, environment binding references, nested and unbounded parallelism, collaboration, extensions, and reusable assets. Studio project selection is local organization for one operator; it is not multi-user authorization, and project membership never grants runtime capabilities.

The project workflow route uses the reusable `WorkflowStudio` IDE mode. `WorkflowDesigner` owns document tabs, save/run controls, settings, and the lower panel; `WorkflowStudio` supplies observed run history and output through render fragments. A workflow-selection callback keeps the host Explorer synchronized with document-tab changes. The selected-node inspector and graph navigation remain in the Razor library; host-specific layout/theme CSS remains in Studio. These view and selection changes do not own execution or introduce another persistence layer. For direct catalog-backed execution, the shared client captures a layout only when the saved and supplied definitions have matching canonical draft serialization. The run header owns that presentation snapshot; playback prefers it over a catalog lookup. Layout-only headers are structurally and size-validated before persistence and on read, without claiming folder provenance. Embedded hosts can continue using the non-IDE save/publish interface.

The built-in pure-text MCP demonstration subprocess disables generic-host configuration defaults. It does not load or watch the calling application’s appsettings; real configured stdio servers retain their own normal process configuration behavior.

## Package boundaries

Core's canonical node-family catalog includes advisory effect-boundary and
editor-neutral authoring metadata alongside activation, state, limits, and
evidence metadata. These flags are not serialized workflow data and do not
grant host capabilities, select runtime behavior, or replace schema-specific
validation. Fixed pins for registered core families are defined once by the
static descriptor registry and projected consistently by graph editing and
validation; configuration-derived pins remain owned by the descriptor resolver.
The descriptor registry does not replace runtime dispatch, host admission, or
historical playback contracts.
See [node effect and authoring metadata](decisions/0022-node-effect-and-authoring-metadata.md).

The Core-only graph-template proof seam builds on the pure graph-function
contract without changing workflow schemas or runtime execution. It validates
a template snapshot against the same bounded data graph, rejects effectful or
dynamically pinned nodes, and can extract selected workflow data subgraphs when
callers provide explicit typed boundaries. It expands snapshots with fresh node
IDs and remapped data connections. Template documents use a strict versioned JSON
envelope with a canonical definition hash and bounded import size. Catalog-backed
Studio projects persist exact template revisions in a separate authoring-only
catalog with logical folders; folder-backed source projects do not read that file.
The source-node map is informational and non-live;
no capabilities, credentials, or runtime subscriptions cross the boundary.
Selected workflow-subgraph extraction and folder-source persistence remain
deferred until those contracts are separately proven. Catalog-backed Studio
projects expose exact template revisions through a typed insertion dialog with
replacement preview and one editor change. See [pure graph-template proof
seam](decisions/0023-pure-graph-template-proof.md).

The arrows below mean project dependencies, not network requests. Core has no external package dependencies. The Razor library depends on Core and rendering support, not the concrete runtime, SQLite, or MCP transport. Its CSS and graph assets are local and self-contained; theming is scoped to the component and inherited tokens without changing unrelated host controls. Studio chooses concrete services at the composition root. Its local Settings page manages OpenAI-compatible Chat Completions connections keyed by stable IDs; edits replace the live executor registration for that ID and affect future runs. API keys are protected in the Studio data directory and omitted from descriptors. Deletion removes a locally saved registration without checking workflow references. AgentStarted evidence snapshots the selected model descriptor, optional context window and all configured pricing metadata; model responses capture provider-reported token usage plus nullable cache dimensions. The run viewer displays token totals, cache counts, latest completed prompt usage against the configured context size, and an estimated cost when every observed priced component has a rate. It marks those context figures as last completed while a newer request is in flight, and counts explicit host context-compaction evidence. These estimates are observational, not billing guarantees. This local management surface inherits the development host’s loopback-only, unauthenticated boundary. Architecture tests enforce these inward boundaries.

Agent tool failure events retain the binding, a stable failure code, a safe bounded reason, and the dispatch disposition; arbitrary host exception messages and MCP server error text are excluded from durable evidence and model correction feedback by default. A host may explicitly allow a known MCP server-declared failure, or a post-dispatch exception matched by its trusted definitive-failure classifier, to receive fixed corrective guidance up to the bounded agent feedback limit; this is model-driven correction, not an automatic tool retry. Authorization, contract, budget, timeout, transport, and outcome-unknown failures remain terminal or uncertain and are not fed back. The classifier is registration-owned and must not classify cancellation, timeout, transport, authorization, or contract failures. Playback uses correlated tool authorization/failure and model-response evidence to show the failed binding, failure category, safe reason, and relevant input path where available. Richer server/host diagnostics remain outside VAW evidence and must be consulted through the owning host/server's own diagnostics. Recoverable `tool.failed` evidence settles that specific failed attempt for read-only reconciliation; uncertain outcomes remain unresolved.

```mermaid
flowchart TB
    Studio["Studio: application composition"] --> Blazor["Blazor: editor and playback components"]
    Studio --> Hosting["Hosting: catalog and background runtime"]
    Studio --> Agents["Agent Framework adapter"]
    Studio --> Providers["Optional OpenAI provider adapter"]
    Providers --> Agents
    Providers --> Core
    Studio --> Mcp["MCP adapter"]
    Studio --> Http["Observation HTTP client"]
    Http --> Core
    Hosting --> Agents
    Blazor --> Core["Core: definitions, layouts, revisions and interfaces"]
    Hosting --> Store["Host-selected run store: file or SQLite"]
    Hosting --> Core
    Agents --> Core
    Mcp --> Core
```

## Editing and versioning

`WorkflowDefinition` is executable JSON with a stable `WorkflowId` and an optional user-facing `DisplayName`. The ID remains the key for storage, imports, integrations, and workflow calls; the display name is versioned with the definition and appears in Studio lists. `WorkflowLayout` is separate presentation metadata for positions, labels, comments, sections, and reroutes. Layout-only edits do not change the executable content hash. The designer keeps local immutable edits and a shared undo/redo history until the user explicitly saves. The searchable library, contextual palette and output-pin creation all call validated Core graph operations. An additive UI-only `WorkflowGraphEdit` combines semantic and placement changes into one history entry; it changes no execution or artifact contract. Selected properties, multi-selection, zoom, viewport pan/reset, workspace mode and native fullscreen are view state, while completed node/group moves update presentation layout. Designer and run-inspector views share the same embeddable components and remain independent of backend run ownership.

Definition serialization sorts ID-keyed maps and normalizes indented JSON line endings to LF before hashing, so content hashes remain stable across Windows and Unix.

The Core migration boundary is deliberately explicit rather than a numeric
"latest schema" resolver. The executable registry currently contains only the
reviewed Sequence promotions from 1.47 to 1.48/1.49 and from 1.48 to 1.49.
Each requested operation validates the source hash and exact current schema,
applies a bounded named transform, validates the result, and returns a new
parent-linked revision candidate with in-memory migration provenance. It does
not auto-migrate on load or run, persist or publish the candidate, admit schema
1.50, or migrate the proof-only WorkflowCall seam. The broader metadata
inventory remains discoverability-only; the later bounded 1.49 → 1.50
WorkflowCall migration is documented separately in [Decision 0050](decisions/0050-sequence-workflow-call-public-slice.md).

Catalog-backed callers may explicitly publish a migrated revision through
`IWorkflowMigrationCatalog`. SQLite stores the optional migration provenance
envelope and its integrity hash in schema 4, upgrades older catalogs with
absent migration provenance, and validates stored identity, source hash,
operation chain, and target hash on read. The separate draft-promotion
catalog boundary adds schema 5 columns for canonical invalid-draft evidence;
ordinary publish/load/restore/run paths do not migrate or promote.
Workflow packages created from an explicit migration result use package format
1.1 and carry a bounded canonical source-package envelope and hash plus the
operation provenance; their definition/layout identity and executable hash
remain unchanged. Legacy format-1.0 imports remain provenance-free. Older
readers reject format 1.1 rather than silently dropping migration evidence.
This is historical evidence, not a signature, authorization grant, or automatic
migration instruction. Draft-promotion packages use format 1.2 and preserve
the source definition/layout envelope; legacy format-1.0 and migration format
1.1 packages remain distinct and provenance checks fail closed.

`IWorkflowDesignCatalog` extends the original catalog without breaking its methods. A design save writes definition, layout, generation, and audit entries in one SQLite transaction. A stale generation returns a conflict without overwriting either document. Publication captures an immutable definition/revision and layout; restoring copies a historical version into the draft. Activation selects which revision new runs use. Invalid schema-1.49 WorkflowCall drafts have a separate explicit promotion boundary: SQLite schema 5 stores canonical source-draft provenance, while only a strictly validated schema-1.50 target becomes a revision. SQLite schema 6 stores a separate immutable normalization-provenance record with drafts, including both source/initial-target snapshots and a digest checked on read. Automatic legacy conversion records their exact hashes, schema identities, normalizer version, optional exact source revision, and diagnostics; subsequent edits preserve that conversion record and source snapshot, while restoring a revision clears it. Normalization does not change migration provenance or historical revisions.

Standalone Studio owns a local `projects.json` registry and a data directory for each catalog-backed project. Each such project has its own SQLite workflow catalog plus JSON skill, profile, and graph-function libraries. Workflow IDs and revisions remain unchanged within their migrated catalog. API routes under `/api/projects/{projectId}` and project-aware Studio routes select that catalog; unscoped workflow API routes continue to address the default project. The project identifier is a local selection key, not an authenticated principal or a security boundary. The project manager archives projects instead of deleting their files. The first access to the deterministic `default` project copies the legacy root catalog with SQLite backup and copies legacy skill/profile/function files if the destination does not already exist; the source files are retained. This migration is per-file and repeatable, not a cross-catalog transaction. Studio can download a bounded deterministic source ZIP of current drafts and project assets. A separate **Open folder** workspace reads manifest-indexed source directories, shows a separate hierarchical tree for each open root, and saves workflow drafts plus new immutable skill, profile, and graph-function revisions directly. Markdown files use the local Monaco bundle in the browser, loaded on demand only when a document opens; its pinned build source is in `tools/monaco/`, and CI regenerates the static assets. No runtime CDN or external editor service is required. Newly written source paths use `.workflow`, `.skill`, `.agent`, and `.function` suffixes with JSON contents; previously indexed `.json` paths remain readable. The folder editor presents an IDE-style Explorer and open-file tabs around the graph editor, with run controls, validation issues, and output in a bottom dock. Up to eight roots can be open as tabs; their order and selected ID are saved in machine-local `open-workspace.json`, while the registry retains canonical local paths. Each tab owns a mounted editor session so switching roots preserves unsaved buffers in the current browser circuit; dirty tabs require confirmation before closing. The local tab list stores project IDs rather than duplicating paths or becoming a portable workspace descriptor. Project-scoped catalog APIs return HTTP 409 for folder-backed IDs, preventing accidental edits or runs against an unrelated SQLite catalog, and source snapshot download reads the validated folder. `StudioFolderWorkflowSource`, `StudioFolderSkillSource`, `StudioFolderAgentProfileSource`, and `StudioFolderGraphFunctionCatalog` are deliberately separate from catalog-backed libraries: source edits update only the folder manifest and do not create catalog revisions, activate versions, or write execution evidence. Folder profile, skill, and graph-function libraries are supplied to workflow authoring. Graph-function editing is limited to the existing pure string/Boolean function contract; each save creates a new versioned snapshot, never mutating its selected base revision. Graph-function source revisions use a Studio-owned versioned envelope to persist the visual layout alongside the catalog entry. The semantic function hash and embedded runtime contract remain layout-free, while the project-file hash includes the layout. Legacy catalog-entry assets are read with a deterministic generated layout; legacy source cannot recover unrecorded placement. **Folder workflow source files use stable, collision-resistant paths and are the normal mutable JSON source; valid external edits refresh their manifest hashes, while a pending-save journal recovers interrupted workflow/manifest switches.** Reusable asset content remains immutable and content-addressed; saves compare the observed project manifest immediately before the pointer update, rejecting detected stale state. This is optimistic conflict detection, not an atomic cross-process compare-and-swap: an external editor can still replace a manifest in the check/replace interval. Each open folder editor allows workflow edits and new immutable skill/profile/function versions. Only the active tab watches its tree for file notifications and fully validates the manifest and indexed hashes every 20 seconds; inactive tabs stop watching and revalidate when reactivated. Reload rereads the tree, and dirty buffers require an explicit discard before reload. Browser refresh and Studio restart restore the tab list but not unsaved editor buffers. The watcher is a user-interface signal, not an execution lock, and temporary Git checkout inconsistency is shown as a conflict while the loaded buffer remains intact. The workspace holds no more than eight folder roots at once. The editor uses host-level model/MCP configuration and the host run store; project-owned MCP definition files are not implemented yet. Existing catalog-backed projects continue using SQLite/JSON and are not silently mirrored to folder source.

Every Studio route uses the shared `StudioNavigation` component for the project selector, route links, active-page state, and persisted theme selector. Shared shell styles keep the navigation full width and pages aligned; narrow viewports wrap navigation and reflow content. Browser checks cover every route at desktop and phone widths, including 200% text reflow. The reusable function editor also uses container-based breakpoints so embedded hosts receive a workable canvas and property pane at narrower widths.

Project-owned authoring assets are workflows, skills, agent profiles, and pure graph functions. Settings for model providers, MCP endpoints, protected credentials, broker registrations, and effective host grants remain global to the local Studio environment. Projects do not yet store environment binding manifests or narrow the process-wide MCP allowlist. Runtime history also remains in the host-level run store. Catalog-backed projects use SQLite/JSON; the **Open folder** workspace reads each open tab’s manifest-indexed source directory and saves workflow drafts and immutable skill/profile/graph-function revisions directly. That source editor is not backed by or mirrored to `IWorkflowCatalog`, `ISkillLibrary`, or the profile catalog. Folder profile/skill/function sources can be provided to graph editing; pure graph functions are authored as immutable project revisions. Catalog-to-folder cutover is an offline operation because open Blazor circuits retain direct mutation references; the migration command and Studio host share an exclusive data-directory lock, and startup recovers a journal before exposing writable project services. The migration captures current drafts/assets only; revision history and runs stay in host storage. Multiple-root tab sessions are implemented. See [local project workspaces](project-workspaces.md) for current behavior and migration sequence.

Folder-backed Studio runs are admitted separately from project catalog APIs. Before execution, `StudioFolderWorkflowRunner` reads and validates the complete indexed source into memory, checks the project and selected asset against the editor's expected manifest/asset hashes, validates executable graph semantics, and creates a runtime revision from the captured definition. Restore-point testing uses the same path after validating the content-addressed archive and does not switch the active manifest. `WorkflowRevision` carries optional captured layout and source provenance into `RunHeader`; this provenance includes project/workflow IDs, manifest hash, source asset hash, layout hash, and for a restore-point run the archive content hash. Runtime input, parameters, payloads, and host execution evidence remain in the single configured `IWorkflowRunStore`; no evidence is written into project or `.vaw/` files. The existing `RunHeader.ContentHash` remains the normalized executable definition hash. The source and layout hashes are separate so presentation changes remain auditable without changing execution identity. Fresh capture prevents later folder edits from changing an admitted run, but it is not a lock against arbitrary Git/editor writers. Provider resolution and MCP grants remain host-owned; selecting a folder or restore point conveys no capability.

Folder-backed projects can export an explicitly selected set of executable workflows as `.vawpkg`. Core owns `WorkflowProjectPackageJson`, a deterministic, bounded ZIP contract whose top-level `vaw.release.json` manifest pins each inner `WorkflowPackageJson` payload and a derived union of package requirements. It does not duplicate snapshots already embedded by workflow definitions. The reader rejects unsafe or colliding paths, unknown formats, mismatched hashes or requirements, and missing/extra files before exposing any workflow; it does not extract files. A consumer resolves logical node/provider/MCP requirements against host registrations and independently checks grants. The artifact installs no assemblies, endpoints, credentials, or permissions. The standalone WorkflowService sample demonstrates package creation from selected package JSON files and direct artifact execution without Studio or a catalog. Production staging, activation, and trusted publisher verification remain future work.

The folder editor's source save order keeps the manifest as the commit pointer. Workflow saves write a stable source file through a bounded pending journal, recover an interrupted file/manifest switch deterministically, and then atomically replace the manifest. Skill/profile/function saves retain the immutable content-addressed write-before-pointer protocol. Both are local optimistic conflict checks, not cross-process filesystem transactions.

Manual local restore points use the same validated ZIP contract inside ignored `.vaw/snapshots/`. They include one manifest and exactly its indexed assets, not an arbitrary recursive folder copy. Restore validates the point, adds only missing immutable asset files, checks the source manifest hash shown in the preview, then atomically switches the manifest pointer. Newer and unindexed files remain untouched. A restore point can also be loaded in memory and executed as a test without switching the active manifest. Missing or corrupt sidecar data affects restore/test history only; folder source and exports remain usable. Snapshot data is capped at 20 points and 256 MiB and is never silently pruned.

A project folder may also hold `vaw.shape-templates.json`, the Studio shape-template library (a copy source for **Insert shape**; see the [user guide](user-guide.md#reuse-a-shape-with-shape-templates)). It is deliberately outside the manifest: an older Studio reads only manifest-listed files and would refuse a folder whose manifest names an unknown asset kind. It is therefore absent from archive exports and restore points, is read through `StudioFolderShapeTemplateCatalog` (bounded, strict, symlink-checked, atomic writes under the folder lock), and nothing in a workflow definition, hash or run refers to it.

```mermaid
sequenceDiagram
    actor Author
    participant Editor as Folder editor
    participant Source as Project source directory
    participant Runs as Host run store
    Author->>Editor: Open explicit project folder
    Editor->>Source: Read manifest and indexed workflow/skill files
    Source-->>Editor: Validated workflow definitions, layouts, and skill revisions
    Author->>Editor: Edit graph or add a skill revision
    Editor->>Source: Verify observed manifest hash
    Editor->>Source: Write immutable content-addressed workflow or skill JSON
    Editor->>Source: Atomically replace manifest pointer
    Source-->>Editor: Saved source snapshot
    Note over Runs: Execution evidence stays outside the project folder
```

```mermaid
sequenceDiagram
    actor Author
    participant Editor as Workflow designer
    participant Catalog as Design catalog
    participant DB as SQLite
    Author->>Editor: Edit graph or annotations locally
    Author->>Editor: Save draft
    Editor->>Catalog: Definition, layout and expected generation
    Catalog->>DB: Begin transaction and check generation
    alt Generation matches
        Catalog->>DB: Save documents and audit, increment generation
        DB-->>Catalog: Commit
        Catalog-->>Editor: Saved draft and layout
    else Another editor saved first
        DB-->>Catalog: Roll back
        Catalog-->>Editor: Conflict, preserve local edits
    end
```

The database schema is version 2. Schema 1 databases migrate by adding layout tables. Older revisions without a captured layout receive deterministic default positions. The definition schema remains independent from the database and layout schemas. Schema 1.6 optionally adds up to 64 user-defined typed scalar parameters with stable IDs, display names, defaults, and bounded editorial descriptions; absent optional JSON members remain omitted so existing definition hashes are unchanged. Descriptions appear as Studio help and have no runtime effect. A `core.workflow-value` node explicitly replaces its incoming string with one resolved parameter value.

Schema 1.9 adds a bounded typed JSON entry path: the Input may declare a `json` output and connect to `core.json.select-string`, which resolves a bounded RFC 6901 pointer and emits text. Schema 1.13 adds `core.json.project`, which maps 1–16 selected JSON Pointer values into a new JSON object, and permits that JSON output to reach the workflow Output. Schema 1.14 adds a JSON-valued parallel join. Schema 1.15 adds an optional expected JSON value kind to each projected field (`string`, `number`, `integer`, `boolean`, `object`, `array`, or `null`); absent kinds preserve the prior pass-through behavior. Schema 1.16 adds recursive mapping contracts for objects and array items. Schema 1.17 adds bounded Loop configuration and one body anchor per Loop. Unified schema 2.0 supports finite static nested Loops with explicit `execute`, `feedback`, `body`, and `done` pins; each Loop is capped at 16 body passes and 16 owned body nodes, while each root workflow run shares 1,024 aggregate body-pass and 65,536 Loop-scoped evidence-event limits across nested Loops and pinned child workflows. Existing single-Loop Fork/Join composition remains supported, but nested Loops cannot be mixed with Fork/Join yet. The original schema 1.17 body remains linear. Object properties name an output field, select a relative JSON Pointer, and declare a nested value kind; required missing properties fail, while explicitly optional properties are omitted. Arrays map each item through a declared item contract and are capped at 64 items. Extra object properties are omitted. A mismatch fails the projection and records the field path and expected/actual kind without recording the offending value. Mapping configuration is bounded to depth 8, 128 schema nodes, 16 properties per object, and 16,384 configuration characters. JSON payloads are limited to 16,384 characters and depth 32; projection names and pointers are bounded. JSON remains a typed graph payload rather than an agent/tool input: select a value to convert it to text before connecting to existing string nodes. There are no expressions, dynamic mappings, or arbitrary conversion nodes. Optional fields are omitted when absent, preserving earlier serialized definitions and content hashes. Core validates port compatibility, and graph editing updates connections and output types atomically.

Schema 1.23 introduces a new explicit graph form with separate `executionConnections` and data `connections`. Its initial runtime subset is Input/Output scheduling plus pure string constants and text concatenation evaluated on demand when Output runs. Schema 1.24 adds `core.text.equals` and `core.branch.boolean`; schema 1.25 adds `core.constant.boolean` and `core.boolean.not`; schema 1.26 allows a bounded Boolean decision DAG with 1–8 Branch nodes and 0–16 Terminate nodes. Input activates one root Branch; each Branch selects exactly one authored true/false edge, which may reach another Branch, Output, or Terminate. Output and Terminate may have multiple incoming alternative edges, allowing reconvergence without an implicit Merge node. Each reached target executes once per run even when several mutually exclusive routes converge. Cycles and unreachable executable nodes are rejected, and at least one structural route to Output is required. This structural rule does not prove predicate feasibility: constants or repeated predicates can still make every Output route impossible for a particular run. String equality is ordinal and case-sensitive; Boolean Branch and NOT accept no text coercion. Pure values are evaluated only when the reached Branch or Output requests them; each `data.evaluated` event records a typed value and the data connection identity, while route delivery is a separate `execution.activated` event and the choice is recorded as `branch.selected`. Termination records the selected success/failure outcome and does not activate Output. Studio exposes schema upgrades through the opt-in authoring preview; playback only reads recorded evidence. Broader control/agent/MCP support and migration of legacy node families remain out of scope. Prior schemas retain their existing edge meaning and serialization.
Schema 1.27 adds pure graph functions to that explicit graph. A `core.function.call` node embeds a hash-checked versioned function snapshot and derives typed input/output pins from the function contract. The function body is a separate data-only DAG with named function boundary nodes; it cannot contain workflow execution edges or nodes outside the deterministic pure-value allowlist. Current schema 2.0 functions support bounded primitive-array and `array<json>` ports with Array literal, Array length, Array get, append, insert, replace, remove, concatenate, and primitive-only Array contains; direct calls and Agent graph-function tools validate exact array values under a shared 65,536-byte budget for compact retained array values across inputs, evidence, and outputs. Array contains shares ordinal string and value-based Int64 equality with scalar comparisons; booleans compare by value and finite doubles compare numerically. It rejects `array<json>` because structural equality is not defined. The runtime evaluates the function lazily when its output is requested and records function identity, inputs, nested evaluated values, and output within the call node's `data.evaluated` event. A function evaluation failure is attributed to the visible FunctionCall node; safe failure evidence includes the function's internal failing node ID and reason. Packages include a matching graph-function requirement. Calls do not resolve mutable catalog entries, execute as scheduler steps, or inherit host capabilities. Studio's Function library persists immutable revisions and folder metadata in its local data directory; its canvas editor validates and saves bounded pure function bodies. Schema 1.28 adds `GraphFunctionTools` to agent configuration as exact immutable snapshots. Only assigned revisions are advertised to the model, calls use a strict named-input schema, and the adapter bounds invocations, aggregate node visits and payload sizes. Each call records its correlation ID, pinned hash, inputs, outputs, evaluated values or failure in the parent run's event stream, so replay is read-only. Graph functions cannot inherit an agent's MCP grants or perform external effects. Workflow packages declare each assigned function as a `graph-function-tool` requirement and contain its snapshot. The local library remains an authoring catalog only; consumer hosts do not need it to execute. Existing workflow-call nodes retain their distinct orchestration lifecycle. Prior schemas retain their existing edge meaning and serialization.

Workflow interface contracts and implementation revisions are project-owned immutable assets. Catalog-backed Studio projects persist them in `workflow-interfaces.json` and preserve them through source archive export/import; folder projects index `.interface` and `.implementation` files under project manifest 1.3. Folder and catalog projects provide typed contract/field authoring, bind operations to validated saved workflow snapshots, and let the graph editor embed an exact implementation revision and operation into a call node. Runtime executes the embedded child snapshot and never consults the mutable project library. The Workflow interfaces panel offers an explicit advisory project audit for missing, same-version drifted, or ambiguous interface and implementation assets. It follows bounded nested calls and links findings to their owning workflow. A newer asset version alone is not drift; findings do not modify embedded snapshots, affect validation, or block execution. Core package and project-release validation derives the transitive interface, implementation, and child-workflow requirement set from embedded snapshots, without requiring the source asset library. Cross-project packaging and broader playback coverage remain unfinished. Assets grant no host capabilities. See [Decision 0063](decisions/0063-workflow-interface-contract-foundation.md) and [Decision 0064](decisions/0064-workflow-interface-asset-storage.md).

Schema 1.31 extends explicit graph dataflow with signed 64-bit integers. `core.constant.integer`, `core.integer.add`, and `core.integer.equals` expose `integer` pins; addition is checked and never wraps. Workflow-value nodes can expose string, Boolean, or integer pins when bound to a parameter of the same type; `number` parameters remain unsupported as graph pins until a deterministic numeric representation is chosen. The Output node accepts string, Boolean, integer, and bounded JSON values and returns their canonical text representation as the workflow result. Workflow parameter defaults and overrides remain portable canonical text, while runtime graph values are typed CLR scalars. Existing schemas preserve their original string behavior. Pure graph functions use the same integer operators and typed interface. Overflow evidence identifies both the failing arithmetic node and the scheduled node that requested its value. Regression coverage includes serialization/compatibility, parameter types, wire matching, function and workflow execution, Boolean branching, and overflow.
Schema 1.38 adds the first persisted Blueprint-style `core.sequence` contract: one execution input and two to four ordered, stable `then.<outputId>` execution outputs, with no data pins. Schema 1.43 is an additive persisted path contract: each output may enter one bounded, acyclic, disjoint linear direct-MCP path ending at the Output barrier. Schema 1.47 adds one explicit `core.sequence.uppercase` step and schema 1.48 adds `core.sequence.reverse`; both carry typed string data pins and `execute`/`then` execution pins, must be terminal before Output, and record ordinary node lifecycle plus Sequence lineage. They are fixed deterministic nodes, not an expression system. Agent descendants remain deferred from persisted schemas. The runtime also contains a non-public proof seam for one Sequence output feeding one host-injected Agent and Output; its private lineage envelope is added to nested Agent evidence for correlation, but it is not reachable from workflow content, Studio, package compatibility, or checkpoint recovery. Runtime evidence binds each ordered output to the persisted Sequence node and execution connection. Schema 1.39 adds `core.convert.string-to-integer` as a pure data node with a required string input and signed-64-bit integer output. Its parser accepts at most 20 UTF-16 code units containing an optional ASCII sign and ASCII decimal digits; it rejects whitespace, separators, non-ASCII digits, and overflow. Conversion failures carry a stable parser version, reason, and input length in node-failure evidence. The node is not part of graph-function bodies or checkpoint recovery.

Schema 1.49 extends the persisted Sequence path contract with zero or more direct MCP nodes followed by at most one `core.sequence.uppercase` and one `core.sequence.reverse` step in either order. Both remain typed execution/data nodes and the final transform must connect directly to Output; this is a bounded chain, not an expression system. Direct 1.47/1.48 promotion preserves stable node, port, edge, and layout identities while older schemas retain their prior terminal-only behavior. See [the transform-chain decision](decisions/0046-sequence-transform-chain.md).

Unified schema 2.0 admits one bounded decision region inside a Sequence output:
a Condition or Boolean Branch selects one of two disjoint arms, both arms
converge at one exclusive Merge, and a linear suffix reaches the Output
barrier. A Condition's selected string output can feed the Merge directly;
Boolean Branch arms require a data-producing execution node before it so the
Merge can resolve the selected value dependency unambiguously. Nested
decisions, loops, cross-output sharing, cycles, unreachable nodes, and
ambiguous or multiple merges remain invalid. The Sequence runtime uses the
selected route to settle its output once and passive playback relies on the
recorded decision, transfer, and settlement evidence. This is an additive
schema 2.0 capability; historical 1.x contracts are unchanged. See
[Decision 0073](decisions/0073-branchable-sequence-output-contract.md).

The in-memory Sequence coordinator stages lifecycle facts for delivery through
the runner recorder. Its event cursor advances only after each recorder call
returns successfully. A callback exception marks delivery uncertain and blocks
automatic replay; persisted history must be reconciled before retry. This is
an in-process delivery guarantee, not proof of atomic multi-event persistence
or commit-with-lost-ack recovery. See [Decision 0070](decisions/0070-bounded-array-iteration-contract.md).

Schema 1.50 adds the bounded public WorkflowCall slice: a Sequence path may
end in one exact pinned string child call after its direct MCP prefix, and the
call must connect directly to Output. Ordinary direct-MCP paths remain valid,
paths remain disjoint, and recursive child identity/grant admission is applied
before execution. The normal runner and serialized package path use the same
validator and barrier settlement. The migration registry promotes only valid
revisions; invalid call-bearing drafts require the separate future draft
promotion boundary described in [Decision 0050](decisions/0050-sequence-workflow-call-public-slice.md).

Schema 1.52 preserves the 1.51 call and transform forms and adds one terminal
plain-text Agent alternative after a pinned string child. The Agent has one
string input/output, finite static limits, and a pinned provider contract; it
does not inherit child or parent tools and cannot use tools, skills, delegation,
routes, graph-function tools, or structured results in this bounded slice.
Available child results, including empty strings, use the normal `out` handoff;
no-result termination, failure, cancellation, and uncertainty bypass the Agent
and retain their existing terminal disposition. See [Decision 0052](decisions/0052-sequence-workflow-call-agent.md).

Schema 1.53 preserves valid 1.52 graphs and adds one bounded JSON child-result
composition. A pinned child must expose JSON input and output. The execution
path still enters Output directly; an optional data-only `JsonSelectString` or
`JsonProject` may sit between `WorkflowCall.out` and `Output.in`, but arbitrary
JSON chains, implicit coercion, post-call Agents, and broader control flow are
not admitted. Studio can author the narrow direct JSON-child form from a clean
schema 1.52 direct-MCP draft by creating a new Sequence output, then append one
selector or projection by replacing the call's data edge. It does not
reinterpret existing calls, Agents, or transforms. The runner stores the child
result as a typed JSON runtime value for the explicit data evaluator and
serializes it only at the public result boundary. See [Decision 0053](decisions/0053-sequence-workflow-call-json-composition.md).

Schema 1.54 preserves those forms and adds a dedicated bounded pure-data chain:
`WorkflowCall.out → JsonProject → JsonProject|JsonSelectString → Output.in`. The
execution barrier remains direct to Output, intermediate values remain typed JSON,
and the explicit 1.53→1.54 migration does not invent nodes or rewrite edges. No
fan-out, shared composition, selector successor, post-call effects, or general
downstream topology is implied. See [Decision 0054](decisions/0054-sequence-workflow-call-json-chains.md).

Schema 1.55 adds one explicit multi-consumer/dataflow proof to those forms:
`WorkflowCall.out` may feed both `JsonProject.in` and `JsonMerge.left`, while the
projection feeds `JsonMerge.right` and the merge feeds the JSON Output. The merge
accepts exactly two JSON objects, shallowly unions their top-level properties in
ordinal order, and fails on duplicate names or on the bounded 32-property,
32-depth, and payload limits. Nested values are cloned, not recursively merged.
The child is evaluated once per input-resolution boundary and its two recorded
data evaluations retain separate connection identity; execution still uses the
direct WorkflowCall-to-Output barrier. Schema 1.54 remains valid under 1.55, and
the explicit promotion is schema-only until an author adds the merge topology.
No arrays, scalars, effectful nodes, arbitrary fan-out, or general merge chains
are implied. See [Decision 0055](decisions/0055-sequence-workflow-call-json-merge.md).

Schema 1.56 adds the first bounded typed container refinement beyond JSON objects:
`WorkflowCall.out → core.json.to-array → core.array.length → Output.in`. The
refinement accepts only a JSON array root, preserves it as an immutable
`array<json>` value, limits it to 64 elements and the existing 32-depth/
16,384-character JSON bounds, and exposes the count as a signed 64-bit integer.
Execution remains the direct WorkflowCall-to-Output barrier. The promotion from
1.55 is schema-only; existing 1.55 graphs remain valid and do not gain invented
nodes. The array chain is deliberately disjoint from the object merge and does
not yet imply arbitrary container operators, fan-out, mutable arrays, or
data-driven control flow. See [Decision 0056](decisions/0056-sequence-workflow-call-json-arrays.md).

Schema 2.0 adds a separate direct-input use of the same bounded array value:
`Input(JSON) → JsonToArray → ArrayLength → Output(Integer)`. It counts arrays
provided by the caller without requiring a child workflow. The graph uses one
lazy Output evaluation boundary, records the existing data-evaluation events,
and retains the 64-item and depth-32 limits. Schema 2.0 also supports one exact
element-selection topology using a signed zero-based integer constant; it
returns the chosen JSON value unchanged and fails with node attribution for
negative or out-of-range indexes. Other array placements remain unavailable
until their execution ordering, evidence, and recovery boundaries are proven.
Historical 1.x definitions keep their original topology contract. See
[Decision 0061](decisions/0061-unified-json-array-input-chain.md) and
[Decision 0065](decisions/0065-unified-json-array-get.md).

Schema 2.0 also admits typed immutable `array<string>`, `array<boolean>`,
`array<integer>`, and `array<number>` values through Array literal, Array
length, Array get, and Array contains nodes. Array contains accepts a matching
primitive item and returns a Boolean; JSON membership remains unsupported
because structural equality is undefined. Strings compare ordinally, booleans
and Int64 values by value, and finite doubles numerically (including `-0 == 0`).
Element types are part of the pin identity and
connections require exact matches. Literals are non-null homogeneous primitive
arrays, limited to 64 elements and 16 KiB of encoded JSON. Pure data evaluation
remains lazy; evidence records the literal, count, or selected scalar value,
and out-of-range selection fails against Array get. Schema 2.0 Input and Output
nodes may declare these same primitive array types. The existing runner string
input carries one JSON array; Output returns compact JSON text. Input parsing
reuses the array item and encoded-size bounds, records typed evaluated input,
and attributes malformed or mismatched values to the Input node. Output
evaluation records the typed array and serializes it through the unchanged
string return API. Package round-trip preserves the declared type and the
definition hash includes it. Schema 2.0 parameters accept primitive array
types and `array<json>` through JSON-text defaults and overrides. Defaults retain
their authored text; effective primitive values normalize to compact JSON
before admission and are recorded through the existing string-valued parameter
map. JSON arrays compact through `JsonElement.WriteTo`, preserving object member
order and number-token spelling; this representation is not canonical JSON.
`core.workflow-value` emits the exact array type, and prompt/template
interpolation uses the same resolved text. Invalid overrides fail before
admission. Schema 2.0 pure-function ports support primitive arrays and
`array<json>`. Current-schema direct MCP argument pins also accept bounded array
types and serialize them as JSON arrays; Sequence-dispatched MCP calls are
covered. Workflow interface ports and checkpoint state remain unsupported for
array values.
Run-scoped variables support primitive arrays, canonical defaults, immutable
transformations, and bounded aggregate state evidence in linear and bounded-loop
execution. Immutable array values can also feed lazy data dependencies consumed
by a bounded-loop body; each activation evaluates its own value evidence against
the same run-level 65,536-byte budget. This does not provide an iterator or
loop-carried immutable state. They also support bounded `array<json>` defaults and whole-value
Get/Set in unified schema 2.0. JSON values compact while preserving member order
and number-token spelling. Immutable array transformations can feed JSON-array
Set. The shared 65,536-byte invocation budget counts each emitted data-evaluation
array value and each variable-state value occurrence, including both values in a
write; it measures compact JSON UTF-8 bytes and does not deduplicate repeated
values. Data-evaluation evidence is informational; playback updates variable
state only from explicit variable events. JSON-array variable state remains
excluded from checkpoints.
The ordinary unified-schema runner creates one private activation owner per
workflow invocation. That owner supplies the same evidence-budget instance to
the data evaluator and all run-scoped variable stores, and counts Loop body
passes against the theoretical maximum derived from the compiled Loop regions
and their authored per-node iteration limits. This guard introduces no new
author-configurable limit; it catches dispatch beyond the graph's existing
bounds. Private structured proofs that reuse a graph across multiple item
activations multiply the derived ceiling by that activation count; their
separate run-budget ledger continues to enforce the outer item bound. Durable
File/SQLite settlement after this guard fails remains under proof and this is
not a typed array-iteration guarantee.
The same owner serializes the ordinary runner's event recorder, assigns the
monotonic event sequence, and updates the execution activation ledger only
after the recorder accepts each event. The ledger tracks active node invocations,
Loop iterations, and Sequence output activations: accepted start/dispatch
evidence opens work, and only matching accepted completion, failure, or
cancellation evidence settles it. Loop passes pair by activation scope (or an
explicit iteration when unscoped), because the Loop node invocation can change
on its feedback edge. Successful root exits (`Completed` and `Terminated`) are
rejected while tracked work remains active. Failed, cancelled, and
outcome-unknown roots remain abort
boundaries and may preserve active work as incomplete playback evidence. Skipped
Sequence outputs do not count as dispatched work. `SequenceRuntimeCoordinator`
remains authoritative for Sequence admission and state; this ledger only checks
the shared accepted-work boundary. `ExecuteCoreAsync` still chooses the
root lifecycle outcome; the owner centralizes recording and ordering rather
than choosing the terminal outcome. It records root start and terminal events
once, rejects events after an accepted terminal, and advances those lifecycle
guards only after successful recording.
In the private array/Break production proof, a Break that ends a frame records
cancellation for any accepted pending Join in that exact scope before the root
can complete; Sequence Break lifecycle evidence also settles the generic
Sequence node activation when that exact activation is still open; it is a
no-op after production Sequence dispatch has already completed the node. These
events describe proof execution only and do not admit public array iteration
or Break.
When a Sequence event callback has an ambiguous commit result, Sequence delivery
is poisoned against automatic replay and the root owner suppresses fallback
terminal writes; the persisted event prefix remains authoritative until history
is reconciled. This uncertainty latch is raised only by Sequence delivery;
ordinary recorder rejections retain their existing reserved-failure behavior.
This does not provide in-process recovery from a lost acknowledgment.
The existing `array<json>` identity also composes in unified schema 2.0 through
Array literal, length, get, append, insert, replace, remove, and concatenate.
It remains a heterogeneous ordered collection of JSON values including null,
distinct from a single `json` value whose root is an array. JSON array input is
limited to 16 KiB before parsing; transformed results are limited to 16 KiB
after compact serialization, with a 64-item outer limit and depth 32 counting
the root as level one. Array transforms preserve object member order and
number-token spelling; this representation is not canonical JSON and does not
define structural equality or hashing. `array<json>` parameters are bounded to
defaults, overrides, typed getter pins, prompt/template text, child parameter
mappings, and output evidence; graph functions also accept exact `array<json>` ports. See
[Decision
0066](decisions/0066-unified-typed-array-values.md), [Decision
0067](decisions/0067-typed-array-workflow-boundaries.md), and [Decision
0068](decisions/0068-typed-array-workflow-parameters.md).

The production Sequence builder also has a proof-only descendant-termination
boundary: a `Terminate` signal preserves the Sequence output lineage into the
collector, where a failure termination settles exactly that activation as
failed before the parent run closes. This does not yet admit data-driven
control flow or successful no-result termination; both require a separate
schema-qualified result contract and replay coverage. See [Decision 0057](decisions/0057-sequence-descendant-termination-collection.md).

Schema 1.57 adds one bounded data-to-control bridge on top of the typed array
slice. The fixed `ArrayLength → IntegerEquals → BooleanBranch` route returns
the integer length on its true arm and sends the false arm to a failure
`Terminate`; the existing descendant collector settles that failure before the
parent closes. Promotion from 1.56 is schema-only for existing array graphs,
and authoring is a guarded atomic edit. This is not a general expression or
data-driven control system; arbitrary predicates, mutable containers, loops,
and successful no-result control exits remain unsupported. See [Decision 0058](decisions/0058-sequence-workflow-call-json-control.md).

Schema 1.40 adds a finite IEEE-754 `number` constant for direct-MCP graphs.
Top-level MCP JSON Schema number properties become exact typed input pins and
are serialized as JSON numbers. Non-finite values are rejected; integer/number
conversion, numeric operators, nested numeric pins, and graph-function number
ports remain deferred. See [finite number primitive](decisions/0006-finite-number-primitive.md).
Schema 1.41 ships the next bounded slice: finite number workflow parameters
may feed typed Workflow value nodes and existing persisted direct-MCP number
pins, while pure graph functions may expose finite number inputs/outputs and
number constants. Schema 1.42 adds the pure `core.number.add` operator with
typed `left`, `right`, and `out` pins. It uses finite IEEE-754 doubles, performs
no implicit coercion, and fails deterministically when the result is
non-finite. Operators beyond addition, conversions, containers, nested MCP
numbers, and generic numeric workflow outputs remain deferred. See [finite
number propagation](decisions/0007-finite-number-propagation.md) and [finite
number addition](decisions/0010-finite-number-addition.md).

Parameter overrides belong to a run, never its immutable published definition. The host resolves defaults and bounded caller overrides before enqueueing, rejects unknown IDs, and stores the complete effective string map in the run header for audit/playback. Workflow packages carry parameter contracts and defaults, but not run overrides or credentials. Values are not secret: consumers should not put credentials or sensitive payloads into parameters because current local run stores record them in plaintext.

An incomplete editor draft may retain topology issues such as missing pins, disconnected nodes, or cycles. Draft serialization and hash calculation permit those issues so users can save work-in-progress; publication and runtime still use strict validation and reject the graph until all issues are fixed. Adding a library node creates it without edges. Insertion is a separate explicit command on a selected wire, and condition nodes can be routed independently to output or termination nodes without an implicit merge. Termination nodes can declare success or failure outcomes; see [workflow termination](workflow-termination.md).

### Sequence Agent topology proof seam

Core exposes a deterministic, non-authoritative analyzer for a future bounded
Sequence path contract. It describes each persisted output path as either
direct-MCP-only or zero or more direct MCP nodes followed by one terminal
plain-text Agent and reports stable diagnostics for sharing, cycles, unsupported
Agent capabilities, invalid pins, and unreachable nodes. Schema 1.43 remains
direct-MCP-only; schema 1.46 admits the bounded mixed path through the normal
runner without granting Agent-owned tools or broader topology. The persisted
schema and runtime boundaries are recorded in [decision 0021](decisions/0021-sequence-agent-topology-analyzer.md)
and [decision 0011](decisions/0011-sequence-agent-path-proof.md). Schema 1.45 separately admits the bounded loop-variable slice;
its topology and evidence boundary are recorded in [decision 0030](decisions/0030-loop-variable-topology-proof.md).
The composite loop checkpoint frame is available through the explicit opt-in
checkpoint host with exact frame/runtime compatibility; default and Studio
hosts remain fail-closed. It is not a second scheduler or a portable workflow
field.

## Execution and observation

Conditional routes can now finish at the workflow Output or end successfully without a result at a schema-1.18 `core.terminate` node. The adapter records this as a distinct `run.terminated` outcome while preserving the single declared Output contract used by Agent Framework; details and the compatibility behavior of the string-returning runner API are in [workflow termination](workflow-termination.md).

Schema 1.19 adds `core.workflow-call` with an embedded immutable child definition, revision/version pin, and content hash. Nested nodes are executed in the parent run with one event sequence and slash-separated `ScopeId`; child run lifecycle events are represented as `subworkflow.*`, and playback displays child activity/evidence without invoking dependencies. Calls are bounded and keep child tools/providers subject to host policy. Call pins inherit the child's declared `string` or `json` Input and Output types, and ordinary graph validation enforces those boundary types. The runtime supports pinned mappings from declared parent parameters to compatible declared child parameters; unmapped parameters retain child defaults. The Studio can inspect a call's pinned child graph and dependencies, compare and apply explicit child revision upgrades to a draft with undo, and preserve the parent graph context during inspection. When the host has no saved child layout, the inspection graph uses a generated layout; it is read-only and does not add layout data to the workflow call. Nested approvals bind to the root run/revision plus every exact pinned call edge and executing child revision, and are checked against the embedded graph and matching event scope before a decision. Host grants remain independently enforced. See [nested workflow calls](nested-workflows.md) and [approvals](approvals.md).

A published run resolves the exact stored revision before enqueueing. When the host registers an admission snapshot provider, Hosting compares the immutable package requirements before journal creation and queue admission; this is a bounded availability preflight, not permission, and live broker checks remain authoritative. The local background worker translates validated linear, conditional, bounded-loop, and bounded-parallel graphs, including JSON input, selection, and projection nodes, to real Agent Framework executors and edges. The loop is a real feedback edge: one initial message and one body return arrive on the same loop input, distinguished by source node and pin. The body repeats while its ordinal string predicate matches and stops normally on a false predicate or the hard iteration cap. Schema 2.0 permits a validated static Fork/Join region as a compositional step inside the single Loop body; branch identities and Loop iteration identity survive the Join return, while parallel regions outside that body and Loop nodes inside branches remain invalid. The same Agent Framework concurrent in-process environment runs those branch activations; the fork sends the same input to two visible branch anchors, and historical fork schemas use a fan-in barrier before the join emits a named JSON object. Unified schema 2.0 routes arrivals directly to the VAW Join executor, which correlates repeated arrivals by fork activation and branch ID. Schema 1.32 adds one explicit 2–8 branch fork/anchor/join region: stable branch IDs name execution pins, the same fork invocation ID travels to each branch, and the join publishes its JSON value only after all matching arrivals. Studio can create this region from a valid schema 1.31 graph, select its initial branch count, add and reorder branches, edit labels without changing IDs, remove empty branches, and remove/undo the full region. Topology edits update fork descriptors, anchors, and join pins atomically; populated branch work must be moved or deleted before that branch can be removed. Branch failure prevents a joined result; already completed external effects are not rolled back. Workflow value nodes read the run's resolved parameter map and emit the value through ordinary node/transfer evidence. The JSON selector emits one selected value as text; the projection node constructs a bounded JSON object from selected values. Loop iteration start, completion, and stop reason are sequenced audit events; replay reconstructs the loop path without re-executing it. The text-template node combines its incoming string with bounded literal and declared-parameter parts through the same non-evaluating renderer used for agent user messages. For direct MCP nodes, new `data.evaluated`, `tool.authorized`, `tool.completed`, `node.started`, and `node.completed` events redact argument/result content while retaining event and invocation identity, sequence lineage when present, and bounded type/character-count metadata. The root `run.completed` event intentionally retains the declared workflow result, including when Output is directly sourced from MCP: this is caller-visible workflow output, persisted and shown in playback. The broker and scheduler use original values. Explicit graph schemas represent control transfers separately from data dependencies, so they do not emit `connection.received` events for direct-MCP data wires. This is a bounded evidence change, not end-to-end confidentiality: the declared result is an explicit disclosure; arbitrary downstream transforms and Sequence aggregation can record MCP-derived values, workflow definitions retain authored static arguments, approval events retain exact plaintext action input, and older histories are unchanged. Tool calls made inside Agent nodes keep their existing evidence shape. A maximum of 32 process-owned contexts share one active execution permit. Paused continuations release the permit while retaining their live framework state and admission slot. A per-run writer sequences control and executor events together; pause is acknowledged between nodes, not inside an admitted agent/tool operation. See [pause and resume](run-control.md). The viewer reconstructs those events without calling executors, models, or tools. Live and playback node cards derive concise activity labels from the current invocation’s latest model, tool, join, or loop event; loop cards show the current iteration and cap, and labels never expose event payloads. The Run inspector's **Loop activations** projection pairs iteration events by node, scope, and explicit iteration number (falling back to invocation identity for older records without iteration metadata); it shows exact-scope body and join evidence at the selected cursor. For incomplete activations, exact-scope `node.failed` and `node.cancelled` events are identified as node evidence without promoting them to an iteration outcome; a sibling failure/cancellation, descendant event, root terminal, or partial prefix cannot establish the whole iteration result. Missing or ambiguous event pairs remain incomplete; the view does not execute nodes.

Schema 1.33 adds one collaborative rendezvous to a static 2–8 branch region. Each branch has explicit publish-before and read-after Agent grants, bounded channel IDs, one finite timeout, an immutable shared snapshot, and a stable branch ID through join correlation. The backend checks grants per operation, records messages/arrivals/release/abort, and playback reads that evidence without agent or tool calls. Its pre/post-rendezvous paths remain linear Agent paths. Schema 1.34 adds one Boolean Branch within each branch of a static schema 1.32 region: both selected outcomes stay inside the owning branch and produce exactly one result at its matching join pin. The Boolean decision and actual execution activations record fork activation and branch IDs. Local exclusive reconvergence through a shared node is a route choice, not a second barrier. Schema 1.34 intentionally does not enable conditions inside schema 1.33 collaboration regions. Schema 1.35 adds two ordered rendezvous phases to a static collaboration region with separate phase boards/snapshots, exact phase/role grants, one deadline across both waits, and cumulative region limits. The Agent Framework waits for every branch at each phase, preserves earlier released/read evidence after later failure, and suppresses join output on abort. Journal validation checks phase identity, ordering, grants, snapshots, reads, and abort state; playback displays each recorded phase without running agents or tools. Studio authoring integration is separate work. See [parallel branch routing](parallel-branch-routing.md), [schema 1.33 collaboration](parallel-agent-collaboration.md), and [schema 1.35 collaboration phases](parallel-agent-collaboration-phases.md).

```mermaid
flowchart LR
    Editor["Studio or embedded client"] -->|"Start exact revision"| Queue["Backend-owned bounded queue"]
    Queue --> Worker["Local background worker"]
    Worker --> Framework["Agent Framework executors"]
    Framework --> Broker["Node-scoped MCP broker"]
    Broker --> Tools["Host-registered MCP servers"]
    Framework --> Journal["Host-selected run store"]
    Broker --> Journal
    Journal -->|"Recorded snapshots and events"| Viewer["Live observation and playback"]
```

Schema 1.36 adds a deliberately narrow direct-MCP graph. Its executable route is a single acyclic Input → MCP tool → MCP tool → Output path; deterministic string constants and concatenation remain lazy data dependencies. A 1.36 direct MCP node retains one string `in` pin and an optional node-owned bounded JSON argument object. Schema 1.37 is the additive Blueprint-style variant: each node persists one typed top-level argument pin per discovered schema property, using stable `arg.<property>` IDs. Connected values override matching static properties; static values fill unconnected pins, and required properties must be supplied by one of those sources. Strings, integers, and Booleans use their matching graph types; numbers, objects, and arrays use bounded JSON pins. Core derives one non-serialized pin/property descriptor mapping and uses it for validator requiredness/cardinality and runner JSON reconstruction, so the canvas, validation, and dispatch share the same contract. When the live binding still matches the node's pinned contract, the Studio may add the schema property's bounded description to the transient port descriptor and selected-node Inputs view; it is display-only and is never persisted or executed. JSON Schema defaults remain annotations and are not copied into static arguments. The complete object is reconstructed before dispatch and the broker remains authoritative for live contract validation and host grants. Existing 1.36 definitions retain their single-input behavior and hashes; nested per-property pins, automatic schema migration, open objects, and heuristic rename handling remain unsupported. Both direct schemas publish a bounded text result on `out`, do not create an Agent or inherit model capabilities, and exclude branches, parallel regions, loops, workflow calls, and approval nodes. In unified schema 2.0, an eligible closed nested object may additionally expose supported scalar leaves as typed input pins identified by canonical RFC 6901 paths; arrays and complex sibling values remain in the static JSON object. The Core descriptor resolves those paths for validation and runner reconstruction, and connected leaf values override only the matching static leaf. This bounded field-pin slice applies to non-approval direct MCP calls; approval payload handling remains separate under Decision 0075.

Schemas 1.14–1.31 support up to four sequential two-branch blocks. Schema 1.32 adds a separate static 2–8 branch region whose labels and display order may change without changing stable execution-pin IDs. The Studio can atomically add, reorder, rename, and remove empty branches, and remove the full region as one undoable operation. Both forms produce bounded JSON join results; historical schemas use Agent Framework barriers, while unified schema 2.0 routes arrivals to the activation-aware VAW Join executor. Unified Core validation now accepts arbitrary finite-depth nested Fork/Join regions with strict single-parent-branch ownership; sibling-shared child regions are rejected, and independent sequential root regions are supported. A normally validated three-level nested graph succeeds through the public runner; versioned accepted-arrival lineage is reconstructed passively and shown by the run inspector. Nested failure/cancellation settlement playback, Studio editing, and package/store compatibility remain in progress. Unified schema 2.0 Loop nodes declare separate `execute` (initial activation) and `feedback` (bounded body return) execution inputs. Core requires one edge at each input, while accepting the earlier unified shape for import and immutable history; when Studio opens a legacy editable draft, it retargets the unambiguous return edge without changing IDs or published revisions. A root Loop may be entered directly from Input or through exactly one Agent (`Input → Agent → Loop`); the Agent receives caller input, runs before the Loop, has no extra execution route, and its data output is unused. Validation and the activation plan enforce this same narrow topology. Other execution prefixes remain invalid. Loop bodies retain the documented bounded topology; see [bounded loop graphs](loop-graphs.md). Schema 1.6 adds workflow-defined string parameters; schema 1.8 adds validated scalar types. Getter nodes pass their canonical text values through the existing string graph. Schema 1.44 adds bounded scalar variable Get/Set nodes; unified schema 2.0 also supports typed primitive-array declarations, immutable transforms, canonical run-scoped values, and bounded data/state evidence in linear and bounded-loop execution. Array checkpoint recovery and mutable array state in parallel, Sequence, collaboration, async, graph functions, or child workflows are not admitted. Conditions select one string output; exclusive merges pass the selected value through for shared downstream processing, while the sole Output can receive alternative terminal routes directly. Neither behavior is a parallel join. Core’s `ConditionalBlockEditing` previews and removes only single-entry/single-exit decision regions, including nested decisions; outside incoming paths cause rejection. `ParallelBlockEditing` previews and removes a selected fork-to-join region as one undoable editor change. See [conditional graphs](conditional-graphs.md) and [bounded parallel graph behavior](parallel-graphs.md). Uppercase/reverse are deterministic operations. The host's `demo.scripted` agent exercises the framework tool loop but does not interpret instructions or contact an LLM. The optional OpenAI provider adapter supplies host-configured factories keyed by stable connection IDs through the official SDK and AI bridge; protocol tests cover its path, while credentialed live-service qualification remains outstanding. Core and Blazor have no provider SDK dependency. See [model providers](model-providers.md). MCP bindings are pinned requirements that must also pass host policy on every invocation. Tool/provider catalogs are authoring choices, not permissions.

Current schema 2.0 allows direct MCP nodes as steps inside a static fork/join
region. Each invocation retains its node-scoped host grant and audit identity;
denial, failure, or cancellation suppresses the joined value. Branch-local
approvals and loops remain unsupported. A pinned WorkflowCall returning
`string` is also a supported branch step: the child settles before its value
reaches the Join, and its grants remain host-owned. JSON-result calls are
rejected by this branch contract. Nested Fork/Join regions have the Core
validation and public-runner success support described in the parallel graph
contract, while Studio authoring and failure/replay behavior remain in progress.
Historical schemas keep their prior admission rules. See [Decision
0071](decisions/0071-direct-mcp-parallel-branches.md) and [Decision
0076](decisions/0076-nested-fork-join-composition.md).

Schema 1.7 optionally embeds reviewed text-only skill revisions and per-agent structured user-message parts, plus an optional low/medium/high reasoning effort request. Schema 1.8 adds typed scalar parameters and can expose an allowlisted choice parameter as an agent reasoning-effort input. The agent's existing `instructions` remain the system message; the user-message template resolves only incoming text and declared parameters. A run records the resolved model request, reasoning preference, and exact assigned skill IDs, versions, and content hashes. Providers advertise whether the adapter can send this option; compatible endpoints may still ignore it. Imported skill text cannot grant MCP access. Schema 1.29 adds mutually exclusive static-or-parameter bindings for an Agent node’s per-response output-token cap and parent-plus-delegate total-token budget. Their integer workflow parameters are range-checked both at definition validation and run admission; the resolved value is recorded in `agent.started`, while the full effective parameter map is stored on the run header. Model identity and capability grants remain host-resolved. Studio's local Skill library manages revisions and folders, while the published definition carries the assigned revision text; a consumer service can execute it without Studio. This is a bounded text capability, not arbitrary skill scripts or remote skill resources.

Schema 1.30 optionally gives an Agent node authored execution routes. Each stable route ID maps to an execution output pin, while labels and descriptions are authoring metadata. The Agent Framework adapter provides an internal `select_route` function whose enum only includes those IDs; it is invocation-scoped, is not an MCP capability, and cannot invoke another node. The runner latches the proposal and only commits it after the agent finishes successfully with exactly one valid choice. Missing, duplicate, or unknown selections fail closed, and a choice made before a later model/tool/limit failure is discarded. Event evidence distinguishes proposed, rejected, committed, and discarded selections; route activation uses the normal execution event path, so playback remains passive. Providers must support function calling. Removing a route leaves now-invalid outgoing edges visible as draft validation issues rather than silently deleting user-authored wires. The Studio saves such incomplete drafts but blocks publish and execution until validation passes. See [agent-selected routes](graph-values.md#agent-selected-routes).

Live debugging builds on the host-owned `IWorkflowExecutionGate` and optional
`IWorkflowDebugControl`. Breakpoint sets live in the active continuation and
are recorded as `debug.breakpoints.changed`; a hit records the target node and
pauses before admission. One-node stepping resumes that same continuation and
pauses at the next boundary. Neither control changes workflow source, cancels
in-flight provider/tool work, nor reconstructs execution from history. Step is
currently offered only when the graph has sequential node boundaries; routed,
conditional, loop, parallel, and nested-call stepping needs explicit activation
semantics. Only nodes with a runtime execution-admission boundary expose a
breakpoint; pure data nodes are evaluated as dependencies of an admitted node.
Playback reads the recorded breakpoint and pause events only.

## Versioned agent profiles

Schema 1.11 embeds immutable agent-profile revisions; schema 1.12 adds optional pinned coordination-channel membership to those profiles. The local Studio Agent Designer authors and organizes profile versions, while assigning a profile snapshots its stable model connection ID, instructions, MCP tool contract and description hashes, optional inference controls, selected skill text, and channel IDs into the workflow. Model/endpoint versions are mutable host settings, not dependencies of the profile. Profile package requirements remain explicit; there are no endpoints, credentials, or policy grants in the profile or export.

Schema 1.33 persists one static collaboration-region record tying a parallel fork, a branch-keyed `core.parallel.rendezvous`, and a matching join together. Its grants retain the original phase (`publish` or `read`) field. Schema 1.35 adds a second ordered rendezvous ID and phase/role grants (`phase1`/`phase2`, `publish`/`read`); Core validates both barriers and exact straight-line branch membership. The optional model members are omitted from schema 1.33 JSON. `WorkflowJson.SerializeDraft` permits intermediate collaboration configuration and invalid routes; strict package, publication, and run codecs use full validation. Studio keeps schema-1.33 grant controls and serialization unchanged, and binds phase/role controls only after an explicit 1.35 upgrade. See [schema 1.33 collaboration](parallel-agent-collaboration.md) and [schema 1.35 collaboration phases](parallel-agent-collaboration-phases.md).

`WorkflowRunner` admits each fork activation with a finite effective timeout, derived from the workflow setting or host default, then routes each branch through the ordinary graph scheduler. It attaches collaboration send/read functions only to the exact authorized Agent invocation; profile delegation does not inherit them. `ParallelCollaborationExchange` orders concurrent messages by observed append order and parks arrivals without holding an execution permit. Schema 1.33 releases one immutable snapshot after all branches arrive. Schema 1.35 releases a phase-1 snapshot at its first barrier and a separate phase-2 snapshot at its second barrier; both waits share the fork-started deadline and the region-wide 8-channel, message-count, and 65,536-byte snapshot bounds. After either release, a later branch failure or cancellation aborts the region and prevents the join value; already completed effects are not rolled back.

Versioned execution events carry the region/fork activation identity, effective timeout, exact sends/reads and grants, phase-specific arrivals, canonical release bytes and digest, branch outputs, and abort reason. `RunStoreRecords` validates those journal prefixes on writes and reads, including phase order, exact snapshot/read references, cumulative bounds, and terminal status. `ParallelCollaborationPlayback` renders the recorded lifecycle and exact persisted values without model/MCP calls; unsupported payload versions and incomplete prefixes are marked unavailable or partial. Studio keeps the schema-1.33 single-rendezvous controls and adds an explicit upgrade action for schema 1.35. The upgrade adds an unwired second barrier, maps existing grants to phase 1, and exposes phase/role controls; authors wire all paths themselves. Invalid drafts save with visible diagnostics, while publish/run remain blocked. Schemas 1.32–1.34 serialization and hashes remain unchanged; workflow packages never include provider endpoints, credentials, or host authorization. Collaboration excludes nested/repeated barriers, loops, retries, dynamic membership, and interrupted-run recovery.

The Microsoft Agent Framework adapter exposes each assigned profile as a request/response function on the parent. The child runs through the registered host provider and a child-specific tool scope made from that profile's exact tool bindings. The scope intersects profile requirements with the existing host authorization policy for the parent workflow node, and tools are never copied from the parent. The bounded slice allows four assigned profiles and four child executions per parent invocation, one delegation level, and 16,384-character tasks. Each child has the existing provider timeout and optional output-token cap. A schema-1.22 total-token budget configured on the parent is shared across its delegated calls. Child events preserve run and revision, use distinct invocation IDs, and include profile identity plus parent/child correlation. The viewer replays persisted events only. See [agent profiles and bounded delegation](agent-profiles.md).

When at least two profiles are assigned, the parent also receives a team function. A call fans the same task out concurrently to all assigned profiles (maximum four) and returns an ordered JSON array with each profile's identity and output. Individual and team calls share the four-child-execution limit. A failed member cancels siblings where possible and suppresses the aggregate; already completed external effects are not undone. The aggregate is bounded to 80,000 characters. WorkflowRunner serializes concurrent event writes under one run sequence gate. `agent.team.*` lifecycle events and child-correlated model/tool evidence are persisted together, and the run viewer identifies the active subagent on its parent node.

For schema-1.12 profiles, the adapter supplies `channel_send` and `channel_read` functions only to delegated children, and only for memberships in their exact immutable profile. The tool schemas enumerate those channel IDs and the board rechecks membership at invocation. Sequential `delegate_N` calls made by one parent share a transient board scoped to that parent invocation; each `team_0` call creates a separate board scoped to its unique team invocation. Neither board is shared across parent invocations or runs. Each board caps messages at 4,000 characters each, 32 per channel and 64 total. Send and read evidence is written under the child invocation; read evidence includes the ordered messages returned to the model. The event journal is the playback source. The parent model selects sequential delegates through its assigned tools; this is bounded tool orchestration, not persistent memory, shared mutable profile state, or a graph-level join. Aggregate token/time budgets remain future work.

Schema 1.10 adds an optional per-agent maximum output-token setting, bounded to 1–16,384. Definitions without it preserve the legacy 1,024-token request cap; newly edited settings are serialized into the immutable definition and recorded in `agent.started` and `model.requested` evidence. Schema 1.21 adds maximum model turns (positive integer, default 8; `-1` means unlimited), an optional positive whole-number timeout that overrides the model connection default (blank uses the connection timeout), and opt-in structured JSON results. The initial model request counts as turn one. Structured mode exposes a built-in `submit_result` function and changes the agent output pin to JSON containing status, payload, and message. Task-level failure and runtime outcomes are returned as values for a JSON selector and Condition to route; host cancellation still cancels the run. Schema 1.22 adds a 1–100,000 provider-reported total-token budget shared with delegated profiles. Each request is capped to remaining budget where possible, and an over-budget response is recorded then rejected before Agent Framework can invoke its requested tools. Providers must report usage; missing usage fails closed. A single prompt or requests already in flight may exceed the threshold, so this is not a guaranteed billing cap. Turn/time/token limits record `agent.limit_exceeded`; other structured runtime values record `agent.outcome`. The Studio exposes provider-supported reasoning **Off** as an explicit `none` preference, distinct from leaving the setting at provider default. Adapters may send supported settings that a compatible endpoint can still ignore or clamp.

The prompt editor displays text tokens (`{{input}}` and `{{parameter:ID}}`) over the structured prompt-part contract. Its codec escapes backslashes and literal opening braces, rejects unknown/incomplete references, and does not evaluate expressions. The picker appears as an unfinished `{{` token is typed; suggestions can be reached by keyboard and selected with Enter. Only the editor representation is text; persisted definitions still store typed literal/input/parameter parts. System instructions remain a plain trusted host-authored field, so caller input is not implicitly elevated into that role.

Studio's local MCP library connects Streamable HTTP endpoints or launches explicitly configured stdio programs. Discovery reports every returned tool as supported or excluded with a schema/description reason, and only supported tools can be enabled. HTTP endpoint and bearer-token settings, stdio executable/arguments/working directory, and protected explicit environment values stay in local Studio configuration. Stdio uses structured process arguments, a small SDK-provided base environment allowlist, explicit configured variables, disabled environment inheritance, bounded operation timeouts, and client/process disposal. Its MCP client leaves protocol selection to SDK negotiation: it first probes the current `2026-07-28` `server/discover` protocol, then falls back to an initialize-capable revision when needed. The SDK's default probe timeout is five seconds; the enclosing connection operation remains bounded by Studio's 30-second deadline. Studio starts a fresh stdio process for discovery and each tool connection; it does not keep a persistent process pool. This is local process launch under the Studio OS user's authority, not sandboxing. Studio's Streamable HTTP client remains pinned to `2025-11-25` until the newer protocol's changed HTTP session semantics have dedicated compatibility coverage. Workflow definitions and packages contain only logical tool IDs and pinned hashes; a consumer must register matching connections and host policy itself.

Agent tool arguments support nested bounded objects and arrays of `string`, `integer`, `number`, and `boolean` values, with required/optional fields, scalar enums, string/array length bounds, regex string patterns, and numeric minimum/maximum constraints. Patterns are limited to 256 characters and the .NET non-backtracking regex subset; matching has a 50 ms timeout. JSON Schema `default` is accepted as annotation metadata and is not used to make an argument optional or permit null. An omitted `additionalProperties` is normalized to `false`; omitted array bounds receive the Studio limit of 64 items. Limits are 32 declared properties per closed object, nesting depth 8, 64 array items, 8,192 characters per string, 1,024 values, 65,536 characters per call, and 16,384 characters per schema. Unsupported keywords, open/dynamic objects other than the bounded explicit `{}` map case, unions, references, and non-text MCP results remain unavailable. MCP descriptions are trimmed and limited to 2,048 characters. The discovery UI reports unsupported schema keywords and overlong descriptions instead of silently hiding a tool. New workflow bindings pin the description hash separately from the existing input/output schema hash. Legacy bindings without a description pin remain valid for compatibility. The explicit MCP graph node maps ordinary input text to the conventional `text` argument; a JSON object input can supply the supported typed arguments. The agent adapter publishes the tool's normalized discovered schema to Microsoft.Extensions.AI and passes model-produced arguments as JSON to the broker. The broker rechecks pinned hashes and recursively validates argument names, presence, values, and limits before dispatch. The broker checks a node's requested contract and effective host policy before invocation, including tools exposed to an agent. Configured servers run under the local Studio operator's trust boundary; they are not a sandbox or a production tenant boundary.

Consumer hosts may additionally register digest-pinned container MCP tools through `ContainerMcpToolRegistration`. Each invocation launches a disposable Docker worker with no network or inherited environment, read-only root, dropped capabilities, non-root identity, resource limits, and a small no-exec temporary filesystem. By default it has no host mounts. An explicitly configured worker may receive one read-only directory containing only a private Unix socket; requests through that channel are narrowed to configured binding IDs that are also pinned on the active node and rechecked by the normal broker under current host grants, contracts, budgets, and audit. Chained worker capabilities are denied. A host may pin one versioned .NET extension assembly by SHA-256 in the container image; only the isolated worker loads it, through the `IWorkflowExtension` contract. Docker Engine, its runtime, host kernel, and reviewed image remain trusted parts of the host boundary. Linux CI is being extended to verify network, environment, host-path, root-write, temporary-filesystem, direct broker, delegated broker, and assembly identity/execution behavior; Windows CI verifies compilation only. See [containerized MCP workers](extension-workers.md) and [isolated .NET extensions](extension-assemblies.md).

```mermaid
flowchart LR
    Studio["Studio MCP and skill libraries"] --> Draft["Agent selections in draft"]
    Draft --> Package["Portable published definition"]
    Package --> Host["Consumer host resolves MCP bindings and policy"]
    Package --> Skill["Embedded exact skill text"]
    Host --> Run["Backend agent execution"]
    Skill --> Run
    Run --> Evidence["Recorded model and tool evidence"]
```

## Persistence and failure boundaries

SQLite stores drafts, immutable revisions, layouts, and catalog audit. The separate `IWorkflowRunStore` persists each run's pinned definition and execution evidence. The default file implementation publishes complete snapshots atomically; the optional SQLite implementation commits event batches with sequence/status in one transaction. Runtime/controller and read-only observers can share a host-selected store. Catalog and run stores do not share a transaction. Runtime ownership is exclusive even with SQLite concurrency checks; the ordinary local runtime interrupts unfinished runs after restart. A separate opt-in checkpoint host can explicitly rehydrate deterministic graphs saved in a suspended state. Historical payload viewing makes no live calls. SQLite schema 3 keeps operator assertion records in a separate table and transactionally validates their current evidence cursor; these records never modify execution history. The assertion service is an optional trusted-host capability, not a mapped endpoint, and hosts must supply authenticated actor identity and enforce access policy. See [run storage](run-storage.md) for compatibility, store selection and failure boundaries.

The development host permits only loopback/same-origin access and refuses non-Development startup. These checks are containment, not authentication. Audit actors are development placeholders. Outside the bounded direct-MCP event redaction described above, captured text can remain plaintext; there is no workspace authorization, distributed ownership, transactional crash repair, end-to-end payload confidentiality, approval durability, extension sandbox, or production readiness claim. See [runtime configuration](runtime-configuration.md) and [roadmap and current scope](roadmap.md) before integrating a host.

### Older-reader diagnostic and unreadable entries

Strict loaders (`UnmappedMemberHandling.Disallow`) reject members they do not map. Core's `ReaderFeatureRegistry` is a tiny data table of newer-format features, each a name plus JSON path markers (`**.outputShape`, `**.inputs.*.shape`, `**.inputs.*.dataType=json`). When a definition, package, graph-function, interface or project-source load fails on an unmapped member that matches a row, the loader throws `NewerReaderFeatureException` (a `JsonException`; code `reader.feature.unsupported`, message `requires newer reader: <feature>`) instead of the generic error. Any other failure, including a malformed value for a known member, keeps the generic error. Current rows: `shaped-json-output`, `shaped-json-function-ports`, and `for-each` (the typed `core.for-each` and `core.break` node types). `WorkflowRequiredFeatures.Of(definition | function | package)` derives the features content uses from its serialized shape; it persists nothing and changes no hash or schema version. This build understands its own rows, so it loads that content normally: the diagnostic is observable only in a build that ships a row before it implements the feature, and is proven here with a scoped test registry row. Type-value markers (`path=value`) feed `RequiredFeatures` only; a loader never fails on a string type value, so they are not classified at load time. Instead, validation reports an unknown node type or version as `node.unsupported` (code unchanged) and, when the type is a registered type marker, appends `requires newer reader: <feature>` to that message.

Studio isolates such entries. `StudioProjectSourceArchive.ImportAsNewProjectSkippingUnsupportedAsync` (used by the import endpoint) and `StudioFolderGraphFunctionCatalog.ListAssetsWithSkipped` / `ListAssets` skip an entry only when it fails with the named diagnostic, report it by path, ID, feature and code, and continue; the Projects page shows the skipped entries after an import. Corrupt or otherwise unreadable entries, hash mismatches and manifest errors still fail the whole operation, and `ImportAsNewProjectAsync`, `StudioProjectSourceArchive.Read`, `StudioProjectSourceDirectory.Read` and folder writes stay fail-closed. Referential rule: if any accepted entry (workflow, function, interface, implementation, skill, profile; not documentation) holds a string equal to a skipped entry's manifest ID, the whole operation fails with a message naming both paths. Other versions of the skipped entry's own ID are not referrers. The match is deliberately conservative and can reject a coincidental equal string. Writing a new version into a folder that contains an unreadable entry stays refused.

## Reuse and sharing contracts

Core supports [version-pinned workflow expansion and portable packages](reusable-workflows.md). Expansion creates ordinary processing nodes with fresh identities and optional schema-1.3 origin metadata. It adds no runtime source loader or new project dependency. Source updates do not mutate a consumer, and imported provenance does not authenticate an author. Exact MCP/provider requirements travel with copied nodes; host grants do not. Studio uses the same workflow catalog for reusable drafts and publications. Extraction creates a separate draft; insertion is a single local immutable composition edit, followed by normal save/publication. No additional database schema or runtime service is introduced. Package exports read a consistent saved design or an immutable publication, and import only stages local definition/layout edits. Requirement listings report registration availability rather than authorization.

## Headless service integration boundary

`VisualAgentWorkflow.Core` and `VisualAgentWorkflow.AgentFramework` do not reference the Blazor library or Studio. `WorkflowJson`/`WorkflowPackageJson`, `WorkflowRevision`, and `WorkflowRunner.ExecuteAsync` already provide lower-level artifact loading and execution. The caller supplies tool/agent adapters, an event sink, run identity, and cancellation. The current `LocalWorkflowRuntime`, file journal, and SQLite catalog are optional development-host building blocks rather than a production service SDK.

The standalone consumer proof uses these public APIs without a Studio process, browser connection, or renderer. `AddLocalWorkflowRuntime` now provides shared lazy DI registration for that sample and Studio, without creating a catalog or UI dependency. Studio explicitly adds publication-aware clients and its catalog. A stable production SDK, packaged distribution, richer typed contracts, production persistence and durable recovery remain planned. See [local hosting API](hosting-sdk.md).

## Standalone consumer

`samples/WorkflowService` references Hosting/MCP and their inward dependencies, with no Blazor/Studio reference. It loads a reviewed package and reconstructs the operator-configured exact revision, resolves only host-registered dependencies, and executes directly or through the local queue. Its direct/queued modes create no authoring catalog or HTTP listener; SQLite run persistence is optional; optional `serve` mode explicitly enables the separate observation endpoint. Its journal directory has one process owner; stopped/unfinished work is cancelled or interrupted, not crash-resumed. See [service integration](service-integration.md).

## Consumer observation

Core owns the read-only `IWorkflowRunObserver` contract, summaries and cursor pages. Hosting can explicitly map a policy-protected GET-only API over a host-supplied observer; registering a runtime does not enable it. Observation.Http depends only on Core and implements bounded HTTP reads. Studio server configuration supplies named remote sources and credentials, while `WorkflowObservationPanel` in Blazor consumes only the observer contract. A consumer can embed that same panel directly over its journal or an HTTP observer. Read requests never enter execution or control services. The development example provides single-operator bearer authentication; production identity, per-run visibility and access audit remain host concerns. See [consumer observation](observation.md) for limits and data flow.

## Approval gates

Schema 1.5 approval nodes immediately precede a pinned MCP tool. The adapter captures the exact input/tool/revision plus a reserved target invocation ID. The process-owned controller persists the request, releases its execution permit while waiting, sequences a host-attributed decision and reacquires the permit only when approved and not paused. The next tool invocation consumes the reserved identity and still passes broker authorization. The browser owns no continuation, and the separate observation API gains no mutation authority. Requests persist as evidence, not crash-restorable checkpoints. See [approvals](approvals.md).


## Wait node

`core.wait` (schema 2.0) is a host-timed, in-process wait. Core owns the node contract, the 24-hour validation ceiling, the top-level placement rule, and `WorkflowWaitOptions` (host per-wait maximum, per-run budget, waiting-run cap). The runner delegates to an optional `IWorkflowWaitGate` on the execution gate; Hosting's `ControlledRun` implements it with the injected `TimeProvider`, releasing the execution slot while the timer runs and keeping the admission context. It records `wait.requested` and one settlement (`wait.elapsed`, `wait.cancelled` or `wait.interrupted`), and never persists or resumes a timer. `LocalWorkflowRuntime` rejects an over-bound definition at admission. A gate without the capability makes the runner refuse the workflow before it starts. A Wait may also sit in a pinned child of a workflow call or interface call: the child runner records the call's scope and invocation, `ControlledRun` resolves the owning definition from the call path against the pinned revision and hash, and `WorkflowWaitClosure` makes the cap and budget see child waits (a call that reaches a Wait is rejected in a Sequence output or Fork branch). A Wait authored with `mode = "latent"` (Decision 0081, 2026-12-05) runs on the production Sequence route only: the Wait executor registers with the optional `IWorkflowLatentWaitGate` (`ControlledRun`), posts a wrapped request to its own framework `RequestPort` and ends its handler, and a continuation executor behind a null-rejecting `ExternalResponse` edge records `node.completed` and continues along the Wait's edges. `WorkflowRunner` selects its multi-segment run loop only when the definition may hold a latent Wait: it reads one stream per halt, and only at a quiescent halt claims each due wait once, records `wait.elapsed` and sends the response under one lock (a response is never sent mid-stream, after stop or cancel, or after the run closed). See [pause and resume](run-control.md#waiting-on-a-wait-node) and [Decision 0081](decisions/0081-latent-and-time-based-work.md#wait-first-slice-implementation-2026-11-24).

## Deterministic checkpoint host

`CheckpointWorkflowHost` is a separate opt-in consumer API over SQLite and the adapter's native Agent Framework JSON checkpoint path. It commits bounded native state, capture/suspension evidence and the current status together; explicit recovery validates the exact latest checkpoint/cursor and rebuilds identical executors without replaying completed nodes. Deterministic linear/conditional graphs, the bounded linear schema-1.44 variable graph, and schema-1.45 loop-variable graphs with `EnableLoopCheckpointRecovery` explicitly enabled are admitted; loop recovery binds native state, loop cursor, variable snapshot, evidence prefix, and exact frame/runtime compatibility. The default host and Studio remain fail-closed for schema 1.45. It does not change Studio's process-owned queue, and model/MCP/approval recovery remains excluded. Both built-in stores now provide an exclusive local owner handle honored by the ordinary runtime and checkpoint host, while observers read independently. Run-database schema 2 added checkpoint storage; schema 3 adds the separate assertion table. The authoring catalog is unchanged. See [recovery scope and ownership](checkpoint-recovery.md), [variable checkpoint frame](decisions/0028-variable-checkpoint-frame.md), and [loop checkpoint proof frame](decisions/0031-loop-checkpoint-proof-frame.md).


## Schema 1.44 variable state

Schema 1.44 adds workflow-local scalar declarations and explicit typed Get/Set
nodes. The runner creates an isolated store per workflow-call invocation,
records `variable.get` and `variable.set` evidence with versions, and rejects
parallel, loop, Sequence, collaboration, and shared-child state in the bounded
first slice. The deterministic checkpoint host also persists a hashed variable
snapshot for this linear graph and restores it before resumed execution. Core's passive variable reader and the run
inspector reconstruct a recorded prefix without invoking the workflow again.
The Studio workflow settings drawer exposes declarations for the supported
variable schemas in both catalog-backed and folder-backed editors; unified
schema 2.0 additionally exposes the four primitive typed-array declarations
with JSON-text defaults. Folder-backed draft persistence preserves invalid typed
array defaults so they can be repaired in Studio; strict package export and run
validation continue to reject them. Invalid drafts are excluded from callable
workflow choices used for interface implementations.

Unified schema 2.0 predicate-loop passes carry fresh activation frames through
the ordinary runner, giving node lifecycle and data-evaluation evidence a
per-pass scope. Nested Loops derive their own iteration from their own frame;
completion restores the parent frame and iteration. Run-scoped variable-state
events retain the workflow storage scope and carry the loop iteration
separately, so playback reconstructs state across passes without merging
distinct workflow-call stores. This does not enable array iteration or Break.

The private `StructuredActivationGraphPlan` compiles the descriptor-derived
loop topology proof into immutable maps for loop regions, direct body ownership,
and nearest-loop Break targets. Public validation now consumes the topology
proof for finite nested Loops. The normal unified-schema Loop executor uses the
compiled parent owner when creating a pass frame; Break dispatch does not
consume the compiled target yet. Public workflows containing proof-only Break
nodes remain unsupported.

Ordinary graph execution and the private typed-array iteration proof use the
same internal sequenced event writer. It serializes callbacks and advances the
root event sequence and activation ledger only after the recorder accepts an
event. Root lifecycle rules, recorder-uncertainty policy, and Loop or proof
budgets remain with their existing owners; this shared mechanism does not
select or expose iterator/Break behavior.

The private single-stream Sequence/Break proof now enters through
`ExecuteCoreAsync`'s ordinary root lifecycle and event owner. A proof-only root
coordinator callback drives the VAW-owned iterator frames and production
`SequenceRuntimeCoordinator`; each production body dispatch suppresses its own
root lifecycle and sends body and Sequence evidence to the enclosing owner.
The owner emits one root terminal only after admitted body work and Sequence
settlement finish. This seam bypasses the outer Agent Framework graph scheduler
and uses proof-supplied item/frame inputs; it does not implement public array
iteration, Break authoring, or production iterator admission.

A separate private unit-test seam supplies one `StructuredActivationFrame` to
the production Sequence workflow builder and dispatcher without a root
coordinator callback. Agent invocations receive the frame's declared index
parameter; Sequence body-step and settlement evidence retains its activation
scope, and ordinary root lifecycle ownership emits one terminal after
Sequence completion. This qualifies one framed activation only. Repeated-item
admission, graph-derived iterator ownership, integration with ordinary
`BuildWorkflow` scheduling, and public typed-array iteration remain unproven.

The private multi-item coordinator proof parses a bounded typed array, binds an
immutable item/index frame for each item, and invokes the production Sequence
builder serially under the same root event owner. It covers empty, one-item, and
multi-item success, failure/cancellation stopping later admission, and rejected
Sequence evidence preserving the accepted prefix without a root terminal. A
rejected nested evidence callback marks the enclosing root recorder uncertain.
This is proof-only: the root coordinator callback bypasses the outer graph
scheduler, frame admission is not derived from an authored node, and the per-item
inner executions do not share one aggregate work/evidence budget. Persistence,
playback, broader body topologies, concurrency, and public iterator behavior
remain unproven.

A separate private proof runs bounded string items through a validated root
Loop in the ordinary `BuildWorkflow` graph builder. Run-parameter values feed
Workflow Value and Array Get nodes, whose item output supplies parallel branch
Agent inputs; the Loop activation owner creates frames and binds the declared
zero-based index. An additional Agent inside the body proves once-per-item
side effects, and a held Fork/Join sibling demonstrates that another item is
not admitted until the prior Join drains. Empty arrays skip the body. Failure,
caller cancellation, recorder rejection, and a reduced shared Loop-pass budget
also prevent later item admission under their respective conditions. This does
not change Loop validation or add a public iterator contract. A once-before-Loop
execution prefix remains unsupported by the validated topology. The proof is
limited to string arrays and a root Loop; Sequence graphs use another
production builder. Activation-local Break, persisted playback, and budgets
composed across nested Loop/WorkflowCall activations remain unqualified. The
final runtime architecture remains unselected.

## Reconciliation assessment and operator assertions

Core's optional `IWorkflowRunReconciliationObserver` supplies cursor-bound metadata without changing the original observer contract. A pure work projection preserves unsettled model/tool/approval facts even after terminal status; new model/tool call IDs distinguish repeated calls without changing event envelopes. Hosting combines that evidence with checkpoint validation; SQLite reads both under one transaction. The protected observation group adds only a GET assessment route, and the Core-only HTTP client plus embeddable reconciliation panel validate identity/cursor alignment. The panel suppresses stale eligibility on source changes or outage and remains independent of playback. The optional `IWorkflowRunReconciliationDecisionStore` stores a separate append-only human assertion, with exact target and current-head checks in one SQLite write transaction. Assertions never alter the assessment or recovery gates. There is no HTTP mutation route or Studio control; a consuming host must provide authenticated actor identity and authorize access before exposing the capability. See [run reconciliation](run-reconciliation.md).
