# Deterministic visual programming and reusable graph functions

Schema 1.40 adds a bounded finite IEEE-754 `number` primitive for direct MCP
graphs. A Number constant can feed a top-level MCP `number` argument pin and is
serialized as a JSON number; nested numeric values remain JSON pins. Non-finite
values are rejected, with no implicit integer/number conversion. Schema 1.41
adds finite number parameter/function propagation, and schema 1.42 adds the
pure `core.number.add` operator. See the [finite number decision](decisions/0006-finite-number-primitive.md),
[finite number propagation](decisions/0007-finite-number-propagation.md), and
[finite number addition](decisions/0010-finite-number-addition.md).

This is an active product capability, not a claim that the full Blueprint-style language exists. The graph engine supports string, Boolean, signed 64-bit integer, and bounded JSON values, deterministic text/JSON nodes, conditions, bounded loops, parallel blocks, and versioned workflow parameters. Schema 1.23 separates execution edges from pure data dependencies. Schema 1.24 adds ordinal, case-sensitive string equality and a Boolean Branch. Schema 1.25 adds an explicit Boolean constant and Boolean NOT. Schema 1.26 allows bounded branching and reconvergence with 1–8 Branch nodes and up to 16 Terminate nodes. Schema 1.27 adds immutable pure graph-function snapshots as lazy data nodes, first with string/Boolean pins. Schema 1.28 lets an agent expose its assigned function snapshots as bounded model tools. Schema 1.31 adds typed signed-64-bit integer constants, checked addition, integer equality, typed string/Boolean/integer workflow-value getters, and integer pins on pure graph functions. Schema 1.39 adds a strict, visible string-to-integer conversion node; it accepts only invariant ASCII decimal text and emits a signed 64-bit integer, with no implicit coercion. Branch arms may target another Branch, Output, or Terminate; shared targets accept alternative incoming routes and execute once when reached. Acyclicity, static reachability, and a structural Input-to-Output path are required. Static reachability is not predicate analysis, so a valid graph can still have no Output on a particular run if its Boolean values do not select that path. Pure values are evaluated on demand. Branch selection, evaluated values, function identity, inputs, nested values, and activated edge identities are audited; playback does not reevaluate them. Integer overflow and conversion failures are deterministic and record failure against the data node as well as the active node that requested the value. Studio can upgrade valid branch graphs and users add ordinary nodes unconnected. Its local Function library/editor creates immutable revisions; workflow call nodes and agent tools embed exact snapshots. Standalone function asset import/export remains unsupported. Legacy serialized `data` connections still activate downstream nodes under their original schemas, so they are not reinterpreted as pure value wires. General operators and migration of legacy node families remain unsupported. The toolbox should grow into a safe visual programming language for deterministic work, with reusable, packaged functions that feel like small integrated circuits.

## Immutable typed arrays

Schema 2.0 supports immutable, ordered, homogeneous `array<T>` values for
`string`, `boolean`, `integer`, and finite `number`. Add an **Array literal**,
choose its element type, and enter a JSON array of at most 64 non-null primitive
values and 16 KiB. **Array length** returns an integer; **Array get** takes an
integer index and returns exactly `T`. Indexes start at zero. An invalid index
fails at Array get. The literal and operations can compose with other pure
nodes through exact typed data pins, and their evaluations are recorded for
passive playback. **Append**, **Insert**, **Replace**, **Remove**, and
**Concatenate** are pure immutable operations: they return new `array<T>` values
and never update state themselves. Indexes are zero-based; Insert accepts the
end index, while Replace and Remove require an existing item.

**Array contains** accepts an `array<T>` and a matching `T`, returning a
Boolean. It supports the four primitive element types: strings compare
ordinally, booleans and Int64 values compare by value, and finite doubles
compare numerically (including positive and negative zero). Empty arrays return
false. JSON-array membership is unsupported because structural equality is not
defined. See [Decision 0072](decisions/0072-primitive-array-contains.md).

Schema 2.0 Input and Output nodes may declare these exact primitive array
types. A caller supplies one JSON array through the existing string input field
and receives the workflow result as JSON text. The workflow validates the
declared element type and the same 64-item/16 KiB bounds as array literals;
empty arrays are valid. The typed input/output evaluations are recorded for
passive playback, and package round trips preserve the types. Schema 2.0 pure
graph functions accept these four primitive array types and `array<json>` as
exact input/output pins. Their bodies support Array literal, Array length,
Array get, append, insert, replace, remove, and concatenate. JSON-valued arrays
retain heterogeneous values, null, nesting, object member order, and
number-token spelling under the existing 64-item, depth-32, and 16 KiB
per-value bounds. Direct function calls and assigned Agent graph-function
tools validate inputs against the exact declared type. Each
function call shares a 65,536-byte aggregate bound across array inputs, retained
evaluation evidence, and outputs. Playback reads the recorded events without
reevaluating functions or consulting the catalog. When this budget is exceeded,
the failure identifies the internal function node that crossed the bound and
is recorded against the visible FunctionCall node.

Unified schema 2.0 also permits the four primitive `array<T>` types in
run-scoped variable declarations. Defaults use JSON text and are normalized to
compact canonical JSON in the isolated per-run store. Get emits the exact
declared type; Set atomically replaces the complete array. Use a pure transform
and explicitly connect its result to Set to retain an update. Linear workflows
and the existing bounded single-body loop are supported. A per-invocation
65,536-byte budget counts canonical array values recorded by data evaluation
and variable read/write events; exhaustion fails deterministically before a
Set changes its value or version. Playback reconstructs array state from the
recorded event prefix. Checkpoint snapshots reject array variables. Arrays
remain unavailable as direct MCP argument pins, Sequence/parallel state,
shared child-workflow state, and graph-function mutable state.
**Shaped JSON objects (schema 2.0, first slice, 2026-11-25).** A schema 2.0 `core.input` whose `inputDataType` is `json` may carry an optional `inputShape`: a closed list of 1 to 32 flat fields, each `{ id, name, type, required }` with `type` one of `string`, `integer`, `number` or `boolean`. The wire type stays `json`. The `id` is the stable key in the value and the only handle nodes use; `name` is display text, so renaming never changes wiring. At run start the Input rejects, with a field-specific error, a value that is not an object, repeats a key, has an undeclared key, lacks a required key, or has a field of the wrong type (null is never accepted; an `integer` must be a JSON integer in the signed 64-bit range; a `number` must be finite). The existing 16,384-character and depth-32 JSON limits apply. A pure `core.object.get` (`objectGet: { fieldId, dataType }`) reads one field of a directly connected shaped Input and exposes it as a typed scalar pin; validation requires the field to exist in the connected shape with that exact type. Reading an optional field that the value omits fails the node. Studio edits a shape through the pure `GraphEditing` helpers `AddInputShapeField`, `RemoveInputShapeField`, `MoveInputShapeField`, `RenameInputShapeField`, `SetInputShapeFieldType` and `SetInputShapeFieldRequired` (field IDs are generated as `field-` plus eight hex digits, never typed; a field that an object get reads cannot be removed or retyped until that reader is retargeted or removed) and `SetObjectGetField` (the type is copied from the connected shape). Not shipped: shapes on parameters or variables; nesting; a node that builds an object (use JSON projection); redaction classes. See [Decision 0082](decisions/0082-immutable-record-type.md#shaped-json-first-slice-2026-11-25).

**Function-port shapes: Core contract and runtime (2026-12-03).** `GraphFunctionJson.Validate` accepts a scalar `json` function port only when the caller passes `allowJsonPorts`, which the workflow validator does for schema 2.0 function-call nodes and never for agent function tools. A `json` port requires a `shape` (`graphFunction.port.json.shape-required`); a shape is valid only on a `json` port and must be well formed (`object.shape.unexpected`, `object.shape`). A boundary node's type override must equal its port type and boundary nodes carry no shape of their own. Inside a function body, a shaped `FunctionInput` is a shape source, so `core.object.get` validates there, and a shaped `FunctionOutput` must be wired directly from a shaped input with an exactly compatible shape. At a call site the output pin of a shaped port is a shape source and its input pin a shape sink; unlike workflow calls, an unshaped source into a shaped function input is rejected (`graphFunction.shape.source-required`) and compatibility is exact (`object.shape.incompatible`). Extracting a selection that has a shaped json wire is refused. **Runnable in Core and the runtime, and authorable in Studio (step 4, below):** the evaluator validates each shaped json input on entry against the port shape and canonicalizes it (keys ordered by ordinal field ID, scalars spelled by the shared canonical encoder, 16,384-character cap applied to the canonical text), canonicalizes a shaped output the same way, and evaluates `core.object.get` over a shaped `FunctionInput` with the same typed scalar result as the workflow runner. A value that does not fit fails the function-call node with the field-specific error and the internal input node ID. Every retained shaped json text value, including values kept in function value evidence, is charged per canonical UTF-8 byte against the same 65,536-byte aggregate bound as arrays, and exceeding it fails with the existing budget error; evidence records the bounded canonical text, so the same call twice records identical evidence. Functions without json ports behave exactly as before. Agent function tools still reject json ports. See [Decision 0082](decisions/0082-immutable-record-type.md#function-port-shapes-review-outcome-2026-12-03).

**Function-port shapes: Studio authoring (2026-12-03, step 4).** The function library page and the project-folder function editor offer **JSON object** as a port type. An input port declares its closed shape with the same controls as a workflow Input (generated `field-xxxxxxxx` IDs, display name, scalar type, Required, reorder, remove); the editors are one shared Blazor component. An output port copies the shape of the shaped input wired directly to it (**Use the connected shape**, **Replace with the connected shape**, **Remove output shape**); after editing the input shape the output must be replaced again or the pair is flagged `object.shape.incompatible`. Editing a shape saves a new version with a new content hash, and the save message says that workflow calls pinned to the earlier revision keep their old shape until the call is replaced. Core helpers `GraphFunctionShapeEditing` (`SetPortType`, `AddField`, `RemoveField`, `MoveField`, `RenameField`, `SetFieldType`, `SetFieldRequired`, `ConnectedShape`, `SetOutputShapeFromSource`, `RemoveOutputShape`) are the port-based counterpart of the Input editing helpers; a field that a function-body `core.object.get` reads cannot be removed or retyped. The Studio function library, folder catalog, source-archive import and the function editors validate with `allowJsonPorts` (these projects are schema 2.0); agent function tools and extraction still do not. At a call site the node inspector lists each port's shape read-only, and a workflow Input wired to a shaped function input (or shaped child Input) offers **Use the shape the connected call requires** (`GraphEditing.SetInputShapeFromSink`), because compatibility is exact on generated field IDs and a call can otherwise only be satisfied by hand-copying them. `graphFunction.shape.source-required` is now draftable (like `object.shape.incompatible`), so the editor can hold an unshaped Input wired to a shaped call until the shape is adopted; it never publishes. Limits: a function body can only pass a shaped input to a shaped output directly or read fields with `core.object.get`; the library page cards do not summarize port types; the shaped functions and workflows in the Studio were driven in a browser once (see the Decision 0082 note), screen-reader announcements are unverified.

**Shaped JSON boundary extension (2026-11-30).** A schema 2.0 `json` `core.output` may carry the same optional closed-object `outputShape`. A shaped Output validates its value at run time and emits it canonically (keys in ordinal field-ID order, scalars spelled by the shared canonical encoder, 16,384-character cap on the canonical text). Compatibility is exact on field IDs and scalar types, ignores display names and order, and lets a required source field feed an optional target field but not the reverse; it is checked on a direct wire into a shaped Output and on the wire into a pinned workflow call whose child entry Input is shaped (`object.shape.incompatible`, draftable, never publishable). A call whose pinned child Output is shaped is a shape source, so the parent can wire it straight into `core.object.get` and read typed fields by field ID. An unshaped JSON source into a shaped Output or shaped child Input stays valid and is checked at run time. Shapes do not propagate through other nodes. Studio shows the Output shape and copies it from the wired source; fields are edited on the shaped Input. See [Decision 0082](decisions/0082-immutable-record-type.md#shaped-json-boundary-extension-2026-11-30).

**Array fields in shapes (2026-12-03, increment A; runnable and authorable in Studio).** A shape field may be an array of one scalar type: `{ id, name, type: "array", required, element }`, where `element` is `string`, `integer`, `number` or `boolean` and is required exactly when `type` is `array` (`object.shape` otherwise; the element is never encoded in the `type` string, so `array<string>` is still an unsupported field type). Existing shapes serialize byte-identically because `element` is an init-only member omitted when null. Values are validated item by item (each item must be a non-null value of the element type, at most 64 items, an `integer` item must be a JSON integer) and canonicalized in order with the shared scalar encoder; the 16,384-character cap still applies to the canonical text of the whole object, so escaping can reject an array that fit as input. Compatibility requires equal `type` and `element`; the optional-to-required rule is unchanged. `core.object.get` of an array field declares `dataType: "array<T>"` (derived from the shape, never typed) and emits the existing typed `array<T>` value, so it feeds Array length, Array get, Array contains and the other array nodes; the validator rejects a mismatch (`object.get.source`) and `array<json>` (`object.get.configuration`). Array fields work on workflow Input and Output shapes, shaped child Outputs behind a call, and shaped function ports and call pins, including inside function bodies (the primitive-array function gate applies to the array nodes that consume the result, and the function evaluation budget charges the canonical json text and the extracted array). `GraphEditing.SetInputShapeFieldType` and `GraphFunctionShapeEditing.SetFieldType` accept an optional element, and changing a field's type or element is rejected while a get reads it. A build that carries the `shaped-json-array-fields` reader row (marker `**.fields.element`) names the feature (`requires newer reader: shaped-json-array-fields`); an older strict reader rejects the new member and fails closed. Not shipped: Studio controls for array fields (the shape editor has no element selector), nested objects, arrays of objects, `core.object.make`. See [Decision 0082](decisions/0082-immutable-record-type.md#array-fields-in-shapes-nested-shapes-and-a-typed-make-node-review-outcome-2026-12-03). Studio authoring (same day): the shared shape editor's Type select gains **List** with an **Item type** select, used by workflow Inputs and function-port inputs; summaries (Output shape, call-site inspector) read `list of string`; Get object field offers list fields and shows `array<T>`; a guard refusal appears as readable text, and function editors no longer append the C# argument name to it.

**Nested object fields in shapes (2026-12-03, increments 1 to 3; runnable in Core, the runner, function ports and persistence, and authorable in Studio since increment 4).** A shape field may be an object: `{ id, name, type: "object", required, shape }`, where the init-only `shape` is a nested closed shape. `object` is the only new type string; it is not a scalar (`IsFieldType` is unchanged), requires `shape`, forbids `element`, and `shape` is forbidden on every other type (`object.shape`). Limits: depth at most 2 (an object field cannot contain another object field), 1 to 32 fields per level, and at most 64 leaf fields across all levels, where a leaf is a scalar or a scalar-array field (an array is one leaf; an object field is a container and never counts). Field IDs are unique per level only and diagnostics address a field by its dotted ID path (`customer.name`). Values are validated level by level: a required nested field must be present, an optional nested object may be absent but is complete when present, `null` is never accepted, and unknown or duplicate keys are rejected at every level. Canonical form orders keys ordinally at each level and the single 16,384-character cap still applies to the whole canonical text. Compatibility recurses with the same directional optionality at every level, so an optional source field cannot feed a required target field at any depth. Existing shapes and functions serialize byte-identically because `shape` and `ObjectGetConfiguration.Path` are init-only members omitted when null.

A typed nested read keeps `dataType` a scalar or `array<scalar>` and is fenced by a new member, not a new value: `core.object.get` carries `{ fieldId, dataType, path }`, where `fieldId` is the top-level field ID, `path` the one descendant ID below it, and `dataType` the leaf's wire type, derived from the shape and never `json`. The validator resolves the path through the connected shape (`SourceShape`) and reports `object.get.source` at `objectGet.fieldId`, `objectGet.path` or `objectGet.dataType` for a missing field, a non-object intermediate, a path ending at an object, or a mismatched leaf type, and `object.get.configuration` for an empty path, an invalid ID, a path deeper than the shape depth or `json`. The runner and graph-function evaluation read by path through the same `TryReadField`; an absent optional intermediate or leaf fails the get naming the dotted path (`shipTo.city`). Function evaluation charges the same canonical text. Edit guards address a field by ID path: retyping or removing a field is refused while a get reads it or any field inside it (`GraphEditing.SetInputShapeFieldType`, `RemoveInputShapeField` and the `GraphFunctionShapeEditing` equivalents take an `ImmutableArray<string>` path, the string overloads keep working), a nested object cannot be left empty, and `GraphEditing.SetObjectGetPath` selects a leaf by path (`SetObjectGetField` of an object field is refused). Reader row `shaped-json-nested-fields` carries two markers, `**.fields.shape` and `**.objectGet.path`; an older strict reader fails closed on either member and a build with the row names the feature. A port's own shape (`inputs.<port>.shape`) does not match `**.fields.shape`; the only ambiguous spelling is a port literally named `fields`, which the earlier function-ports row names. `RequiredFeatures` also flags run data that happens to contain these member names, a known non-blocking false positive. Studio authoring (increment 4): the shared shape editor offers an **Object** kind at the top level only, rendering an indented `<fieldset>` "Fields of" plus the field name whose controls address each field by id path through the Core path overloads, and Get object field lists readable leaves as `Address › Zip` and writes `ObjectGetConfiguration.Path` through `SetObjectGetPath` (`GraphEditing.ObjectGetLeafChoices`; `ObjectGetFieldChoices` now excludes object fields). Arrays of objects are described in the next paragraph; not shipped: an object-valued get, `core.object.make`. See [Decision 0082](decisions/0082-immutable-record-type.md#nested-object-fields-in-shapes-review-outcome-2026-12-03).

**Arrays of objects in shapes (2026-12-03, gates 1 to 5; runnable in Core and the runner, authorable in Studio).** A top-level shape field may be a list of closed objects: `{ id, name, type: "array", required, elementShape }`, where the init-only `elementShape` is a closed shape for every item, exclusive with `element` (declared after `shape`, omitted when null, so every existing shape and function keeps its bytes and hash). The element shape is one level: scalar and scalar-array fields only, 1 to 32 fields, no object field (`object.shape.elements.object`), no element shape of its own (`object.shape.elements.nested`), and an element shape is refused below the top level (`object.shape.elements.depth`), on a non-array (`object.shape.elements.type`) and together with `element` (`object.shape.elements.exclusive`). Leaf accounting: the list is one leaf in its parent and the element shape's leaves count once, at the declaration, toward the 64-leaf total (never per item). Values: an array holds at most 64 items, each item must be an object (`null` and non-objects are refused), keys must be declared and unique, and a problem names the item with an indexed path (`items[2].zip`); canonical form orders keys ordinally inside every item and the single 16,384-character cap applies to the whole canonical text (64 items of 32 fields cannot fit). Compatibility recurses into the element shape with directional optionality; a scalar-element array never matches an element-shape array (`an array of objects` versus `an array of string`). Older-build check (2026-12-03, run against five real earlier builds, not a scoped test row): nested `shape`, `elementShape`, `itemShape` and get `path` content (workflow, package, draft, function) was rejected at load by every one with a generic `JsonException` naming the unmapped member, and File and SQLite run histories of such runs were rejected with `InvalidDataException: Run header identity/content mismatch` (the content-hash check, not a JSON error). No pre-registry build could name the feature; no build carrying the shaped-json-nested-fields or shaped-json-array-of-objects row existed to observe the named diagnostic.

A get of a list is fenced by a new member, not a new value: `core.object.get` carries `{ fieldId, dataType: "array<json>", itemShape }`, where `itemShape` must be structurally equal to the connected field's `elementShape` (display names and field order included, so a stale copy is reported as `object.get.source` at `objectGet.itemShape`), and `array<json>` is a valid get type only together with `itemShape` (`IsGetDataType(type, itemShape)`; `itemShape` is invalid on any other type, with a `path`, or when it contains an object field or an element shape: `object.get.configuration`). A get never returns a single object. Items are read one at a time: a For Each whose `array` input wire comes directly from a get with an `itemShape` derives the shape of its `item` port (`JsonObjectShapes.SourceShape` for `(forEach, "item")`, one hop, persisted nowhere), so a typed get on `item` validates, runs and reports `object.get.source` like any other typed get; the `item` pin stays plain `json` and the For Each contract of [Decision 0070](decisions/0070-bounded-array-iteration-contract.md) is unchanged. The runtime does not trust the annotation: every typed read re-validates the whole item against the derived shape. Edit guards use one reader resolver that expands `get(itemShape) -> For Each array -> get on item` to `<arrayField>.[].<path>`; remove, retype, rename, required-toggle, move and add on the list or any element field are refused while a direct or derived reader exists, naming the reader. Function ports refuse element shapes with `object.shape.function.elements` (load validation, port type edits and a get with an `itemShape` in a function body), so no function hash changes. Reader row `shaped-json-array-of-objects` carries `**.fields.elementShape` and `**.objectGet.itemShape`. Limits: one hop, top level only, no function ports, no shape on the For Each pin or node, no object-valued get. Studio authoring (gate 6): a **List of objects** kind on a workflow Input (top level only, never in a function port), an indented item-field group edited by id path `[arrayId, elementFieldId]`, `list of objects (n fields)` in summaries and the Get object field select, a hint on the For Each inspector naming the item fields, and a Get on the `item` pin that lists them; guard refusals show in the editor's graph-edit message. See [Decision 0082](decisions/0082-immutable-record-type.md#arrays-of-objects-in-shapes-review-outcome-2026-12-03).

**Typed make (`core.object.make`, 2026-12-03, gates 1 to 6; runnable in Core, the runner and persistence; authorable in Studio since 2026-12-04).** A schema 2.0 `core.object.make` assembles a closed JSON object from typed input pins and is the construct-site counterpart of `core.object.get`. It carries one init-only member, `NodeDefinition.objectMake`, an inline `JsonObjectShape` (declared after every existing node member and omitted when null, so every existing definition keeps its bytes and hash; golden make workflow hash `4f11e0c6254d6d38f388f02338995b738a860aee9bb39f1dfaf754b2671433a1`). Fields are scalar and scalar-array only: an object field is refused with `object.make.shape.nested` and an array of objects with `object.make.shape.elements`; any other malformed shape reports the generic `object.shape` codes and a missing shape `object.make.configuration`. The node has one dynamic input pin per field, keyed by the stable field ID with the field's wire type (`WorkflowDynamicPinIdentityKind.ObjectShapeFieldId`; the pin label is the field's display name) and one `out` pin of type `json`. Every pin accepts at most one wire. A required field whose pin has no wire is the named `object.make.pin.missing` issue at `nodes.<id>.inputs.<fieldId>`: a draftable state (drafts persist and edit) that strict serialization, revision creation, loading and execution refuse. An extra pin or a mistyped wire is `connection.port` and two wires into one pin `data.degree`, like any node; neither is a draft state. `objectMake` on any other node type is `object.make.unexpected`, and a make needs schema 2.0.

A make output is a shape source: `JsonObjectShapes.SourceShape(definition, make.out)` returns the make's shape (the workflow overload only), so a wire into a shaped Output, a pinned child's shaped Input or a `core.object.get` is checked at design time with the existing `object.shape.incompatible` and `object.get.source` checks, and a get by path over a make output validates and runs unchanged (`CheckGetSource` is untouched). A function body refuses a make with the named `function.object.make.unsupported` (and `function.configuration` for the member on any other body node); function ports keep declaring shapes only through their ports. At run time the runner reads each wired pin's typed value, writes the object once and canonicalizes it through `JsonObjectShapes.TryMake`, which ends in the same `TryCanonicalize` every shaped boundary uses: ordinal keys, shared scalar encoding, an absent optional field omitted, a null, wrong-typed, undeclared or unpaired-surrogate value refused, and the 16,384-character cap applied to the canonical text. The canonical output is therefore byte-equal to what `core.object.get` reads back. Edit helpers (`GraphEditing.AddObjectMake`, `AddObjectMakeField`, `RemoveObjectMakeField`, `SetObjectMakeFieldType`, `SetObjectMakeFieldRequired`, `RenameObjectMakeField`, `MoveObjectMakeField`) return new immutable definitions, so undo and redo are snapshots; removing or retyping a field is refused while a wire is attached to its pin or a get reads the field, while a required toggle, a display rename and a move are allowed with the wires attached, like the same edits of a shaped Input. A make is a dynamic-pin node, so insert-on-wire, the clipboard, function extraction and pure templates refuse it, and a wire from a make into a selection crosses a shaped boundary that extraction refuses. Reader rows `object-make-node` (`**.type=core.object.make`, first, so an older validator names it in `node.unsupported`) and `object-make-shape` (`**.objectMake`, the strict-load member) are registered in that order; older readers are simulated with strict pre-change records, not a real older binary. Not built: nested-object and array-of-object pins, function-body make, records, a `with` node, shape propagation through `core.json.project`, and Studio authoring (Decision 0082, gate 7).

Existing `JsonToArray` still produces heterogeneous `array<json>` values,
including JSON null, with its existing bounds and behavior. That JSON array
type is distinct from every `array<T>` primitive type. See [Decision
0066](decisions/0066-unified-typed-array-values.md), [Decision
0067](decisions/0067-typed-array-workflow-boundaries.md), [Decision
0068](decisions/0068-typed-array-workflow-parameters.md), and [Decision
0069](decisions/0069-typed-arrays-in-pure-graph-functions.md).

When a pure graph function fails during a workflow run, recorded failure is
attributed to the visible FunctionCall node. The event reason preserves the
function's internal failing node ID and safe deterministic explanation, so the
failure can be located without treating an internal function node as a node on
the outer workflow canvas.

Schema 1.44 adds linear run-scoped scalar variables with explicit typed Get/Set
nodes and passive evidence playback. Unified schema 2.0 adds typed primitive
array variables, pure transform nodes, and bounded-loop use with an aggregate
evidence budget. Concurrent, Sequence, collaboration, shared child-workflow,
and checkpoint array state require separate reviewed contracts.

Schema 1.58 also provides a visible `core.convert.integer-to-string` node. It formats signed Int64 values with invariant decimal notation, including both bounds, and never performs implicit coercion.

```mermaid
flowchart LR
    Input[Input] -->|data: string| Compare[Compare strings]
    Expected[String constant] -->|data: string| Compare
    Compare -->|data: Boolean| Not[Boolean NOT]
    Not -->|data: Boolean| Branch[Boolean Branch]
    Input -.->|execution: then| Branch
    Input -->|data: string| Output[Output]
    Branch -->|execution: true| Next[Optional nested Branch]
    Branch -->|execution: false| Failure[Terminate: failure]
    Next -->|execution: true| Output
    Next -->|execution: false| Success[Terminate: success]
```

Data wires supply typed values; execution wires activate nodes. The input can feed both pure comparison and output data without activating either data dependency. Branch chooses one recorded execution route, and the false path does not evaluate Output.

For the source-grounded Blueprint concepts, capability map, scope boundaries, and project adaptations, see the [Unreal Blueprint design reference](https://github.com/gnalvesteffer/visual-agent-workflow/blob/main/docs/unreal-blueprint-reference.md). Treat that document's capability targets as roadmap guidance; shipped behavior remains defined by this repo's architecture and focused contracts.

## Blueprint-inspired, adapted for workflows

Adopt Unreal Blueprint's visible, composable dataflow philosophy while making execution rules explicit for server workflows. Do not copy game-frame concepts such as Actors, Tick, latent world state, or engine object references. The visual language should grow through validated node types, never arbitrary source execution.

The planned toolbox includes:

- Typed literals/constants and workflow inputs for strings, booleans, integers, numbers, enums, records/structs, and bounded arrays/maps where their JSON representation is stable.
- Arithmetic, comparison, Boolean, text, collection, and explicit conversion nodes. Type conversions must be visible; no implicit coercion.
- Control flow such as Branch, Select, Switch, Sequence, bounded For/ForEach/While, early return, and explicit success/failure exits. Every loop has a validated maximum; cancellation and run-wide execution limits still apply.
- Variables with explicit get/set nodes and declared scope. Start with immutable values. Mutable state must specify lifetime and parallel branch isolation/merge behavior before it is offered.
- Pure functions that only transform declared inputs, and effectful functions whose MCP/host capabilities are declared as dependencies and checked by host policy.
- Reusable function graphs with named, typed input/output pins, like an integrated circuit. A caller sees a compact function node with its contract; opening it reveals the implementation graph.

## Agent-selected routes

**Implemented in schema 1.30.** An agent can still return a structured JSON field such as `route: "billing"` for ordinary data processing. For direct execution routing, configure the generic Agent node with authored routes. The editor renders one execution output pin per route; the model must never activate an arbitrary edge or invent a destination.

The preferred authoring model is an optional route set on the generic Agent node. Each route has a stable ID, display label, and bounded description; the editor renders one execution output pin per declared route. The model receives a built-in internal `select_route` function whose enum is derived from that route set. It is an Agent Framework function, not an MCP binding, cannot invoke other nodes, and cannot widen tool permissions. The function records a proposed route in the current agent invocation. The runtime activates exactly that authored output only after the agent completes successfully and has made exactly one valid selection. Missing, duplicate, or undeclared choices fail the agent node without taking a route. A selected route remains distinct from the agent's optional structured data result.

This keeps route authority in the workflow definition and avoids coupling the scheduler to model text. Route IDs and pin IDs remain stable when labels change, and the route list is bounded to 16. Validation checks the selected route set, edge cardinality, execution/data pin kinds, and runtime tool payload. Evidence records the route request, acceptance/rejection, final selected pin, and activation identity; playback reads those events only. If the provider cannot make function calls, the node reports a clear compatibility error. Failure, timeout, cancellation, exhausted limits, or malformed output never dispatches a route, even if the model proposed one before failing. Incomplete graphs remain saveable as drafts but validation prevents publish and execution; removing a route does not silently delete its old wires.

| Design | Advantages | Costs and limits | Decision |
| --- | --- | --- | --- |
| Structured output plus a separate Switch node | Provider-neutral when the adapter supports constrained structured output; agent stays focused on reasoning; routing contract is visible as a separate deterministic node. | Requires another node and a typed result schema; current implementation needs a JSON selector and chained Conditions because a multiway Switch is not implemented. | Keep as the general composition pattern and the current workaround. |
| Dedicated Decider agent node | Makes intent obvious and can present route pins as its primary contract. | Duplicates provider, prompt, skill, MCP, resource-limit, structured-result, and evidence settings; risks two agent implementations drifting. | Do not create a separate runtime node type initially. A palette preset/template may be added for discoverability. |
| Generic Agent with declared route pins and internal `select_route` tool | Reuses one agent contract, gives direct Blueprint-style execution outputs, constrains choices to authored routes, and provides explicit route-call evidence. | Requires function-call support and one extra model tool decision; some models may fail to call it or may call it repeatedly, which must fail closed. | Implemented as optional Agent-node configuration in schema 1.30. |

```mermaid
flowchart LR
    Input[Task input] --> Agent[Agent with declared route pins]
    Agent -. internal tool request .-> Select[select_route: stable route ID]
    Select --> Validate[Validate exactly one declared choice]
    Validate -->|success| Route[Selected execution pin]
    Validate -->|invalid or failed invocation| Failure[No route; fail node]
    Route --> Billing[Billing path]
    Route --> Support[Support path]
```

## Graph-defined function tools for agents

**Implemented in schema 1.28.** An Agent node can embed up to eight immutable pure graph-function snapshots and expose those exact selections as tools. The model cannot discover other catalog functions, even if they exist in the Studio. Tool arguments are validated against the function's named input ports, undeclared fields are rejected, and outputs are returned as a JSON object containing the named outputs. The runtime bounds function calls per agent invocation, aggregate node visits, and input/output payload size.

Each tool call has a correlation ID and records its function ID, revision, content hash, inputs, outputs, evaluated pure values, or failure in the parent run's event stream. This evidence is sufficient for replay and does not trigger a new evaluation. The workflow package carries exact function snapshots and a `graph-function-tool` requirement, so execution does not depend on a Studio catalog lookup. Functions remain pure and data-only; they do not inherit MCP grants from the calling agent and cannot perform network, filesystem, or other external effects.

This uses a first-class graph-function tool adapter rather than starting an MCP server for every function. MCP remains the cross-process extension point for independently hosted services, while the native adapter keeps deterministic editor-authored logic in the same execution and audit boundary. Exporting graph functions as MCP tools remains a possible interoperability adapter, not a prerequisite for agent use. Existing workflow-call nodes continue to schedule a pinned child workflow and do not become tools automatically.

Separate a graph function's **availability** from its **authority**. A pure function needs no external grant. A function that invokes external capabilities declares those exact requirements, and the host must authorize them for this function invocation in addition to the parent workflow and agent's selected function list. Do not implicitly pass every tool available to the parent agent into the function. Begin with deterministic pure graphs; add declared MCP effects only after their authorization, retries/unknown outcomes, cancellation, evidence, and replay contracts are defined. Enforce limits on function nesting, graph steps, time, input/output size and capability calls, and reject recursion or a dependency cycle. The model may call an exposed function zero or more times within the agent's own turn/tool limits; each call has its own correlation ID and budget accounting.

The three implementation shapes have different tradeoffs:

| Shape | Advantages | Costs and risks | Direction |
| --- | --- | --- | --- |
| First-class graph-function tool adapter | Native authoring and version pinning; no server to deploy; nested graph events remain in the same audit run; the agent sees normal typed tools | A pure deterministic subset is implemented; future external effects still need declared capability contracts and host authorization | Implemented for pure functions |
| Wrap every graph function as an MCP server | Reuses the existing MCP discovery and invocation boundary; can be consumed by other MCP clients | Adds a server lifecycle/deployment boundary for in-process graphs; complicates local iteration and version pinning; inner graph evidence may be opaque to the parent observer | Optional export/host adapter for interoperability, not the required authoring path |
| Let the agent invoke an arbitrary workflow or schedule graph nodes directly | Superficially maximally flexible | Blurs tool invocation with orchestration; risks bypassing authored edges, validation, deterministic scheduling and capability boundaries; weakens audit/replay guarantees | Avoid |

```mermaid
flowchart LR
    Author["Function Designer"] --> Rev["Publish immutable function revision"]
    Rev --> Allow["Select exact function revision on Agent node"]
    Agent["Agent receives only selected function tools"] -->|"tool call + bounded arguments"| Adapter["Host-managed graph-function adapter"]
    Adapter --> Check["Validate contract, limits and declared effects"]
    Check --> Graph["Execute pinned function graph"]
    Graph --> Evidence["Correlated nested events in parent run"]
    Evidence --> Result["Return declared output to agent"]
    Evidence --> Playback["Read-only replay; no re-execution"]
    Grants["Host grants for exact declared capabilities"] --> Check
```

This composes the existing reusable workflow idea with agent tools, but it is a separate contract: an agent tool must return a bounded result to the still-running agent invocation, while an ordinary workflow-call node returns control to the graph scheduler. Keep these invocation semantics distinct even if the editor later shares a function asset format between both node kinds.

Do not dispatch immediately when `select_route` is called: the model may continue and later fail or exceed a limit. Latch the selection for the invocation, validate it, and emit the route only after successful agent completion. Keep ordinary structured output available independently for downstream data pins.

Events should initially mean a host-triggered workflow invocation or an explicit graph signal within one run. No hidden background listener or frame loop is implied. Asynchronous work must be an explicit awaited node with a cancellation/timeout contract.

## Reusable function contract and current implementation

Schema 1.27 implements a bounded first slice of this contract. Each call embeds a stable function ID, positive version, content hash, named input/output ports, and immutable body snapshot in the consuming workflow definition. Packages include a content-addressed `graph-function` requirement; they need no live function catalog to execute. Function bodies are data-dependency DAGs only, limited to 64 nodes, 128 edges, 16 inputs, and 16 outputs. Schema 1.31 extends the original string/Boolean allowlist with signed-64-bit integer constants, checked addition, and integer equality. Schema 1.41 adds finite `number` ports and constants; schema 1.42 adds finite number addition. Supported port types are exactly `string`, `boolean`, `integer`, and finite `number`; there are no implicit casts. Calls are lazy data values, never execution nodes. Nested calls, control flow, variables, workflow parameters, MCP/host effects, agents, and arbitrary code are rejected. The runtime caps aggregate function-body node visits at 1,024 per run and string values at 16,384 characters. Integer overflow and non-finite number-add results are deterministic failures. It records the exact function ID/version/hash, call inputs, requested output, and evaluated body values inside the caller's `data.evaluated` evidence; replay reads that record only.

The Studio Function library and visual function editor provide local CRUD, folders, immutable revisions, named string/Boolean/integer/number pins, and authoring for the supported pure nodes. Workflow function-call nodes and Agent function tools embed exact selected snapshots; consumer hosts do not resolve mutable library entries. Standalone function asset package import/export and collaboration are not implemented. Hashes establish identity, not author authenticity. Recursion and dynamic function lookup remain rejected; function snapshots never carry credentials or host grants.

This is different from calling another workflow: reusable functions are small typed graph subroutines whose contract is inputs/outputs and declared effects. Workflow calls remain orchestration boundaries with run-level parameter mapping, audit scope, and workflow outcomes. The package model may share implementation primitives, but the Studio should make the distinction clear.

### Selected workflow regions

Core provides a non-mutating extraction plan for selected pure data nodes. It derives typed function inputs from external source pins, groups one source's fan-out, creates one function output per selected source pin, and prepares a `FunctionCall` replacement with function and caller layouts. Studio exposes this action from a selected node's context menu when an authoring catalog is available. The dialog shows the derived pins, saves an immutable revision, and applies the caller replacement as one editor history edit. The `FunctionCall` embeds the exact snapshot and remains valid independently of later catalog changes. The editor rejects a stale draft and reports when catalog saving succeeds but applying the caller edit fails. Browser verification of undo/redo and save/reload remains open; see [Decision 0062](decisions/0062-selected-data-subgraph-function-extraction.md).

```mermaid
flowchart LR
    InputA[Typed input: amount] --> Function[Tax calculation v3]
    InputB[Typed input: rate] --> Function
    Function --> Total[Typed output: total]
    Function -. opens to implementation .-> Body[Pure deterministic graph]
    Body --> Add[Add]
    Add --> Result[Return]
```

## Safety, determinism, and audit

- Validate node configuration, pin IDs, types, graph topology, dependencies, and budgets before publish and again before execution.
- Bound graph expansion, recursion (initially reject it), loop iterations, collection sizes, nesting depth, payload sizes, and total node visits.
- Make pure nodes deterministic and side-effect free. Clock, randomness, filesystem, network, and external services require explicit capability nodes or declared effectful function dependencies; hosts authorize those independently.
- Record function ID/version/hash, invocation scope, inputs/outputs according to the consumer's audit policy, elapsed time, and failure reason. Replay reads evidence and never invokes the function again.
- Keep secret values out of embedded function/workflow definitions and normal payload logs. A future redaction policy must be explicit and versioned.
- Parallel branches may read immutable inputs. Mutable writes require branch-local state and an explicit merge policy; shared last-writer-wins state is not acceptable.

## Delivery sequence

1. Extend the versioned type registry beyond the current bounded string/Boolean/integer/JSON set only when stable serialization, nullability, bounds, and compatibility rules are defined.
2. Add typed constant/literal nodes and a small pure operator set with exhaustive deterministic tests.
3. Expose selected node options as typed pins, with visible defaults and validation errors for incompatible connections.
4. Add declared record/enum/collection types and workflow parameter bindings where there is a clear portability need.
5. Extend the bounded schema-1.44 variable proof to loop, concurrency, nested-workflow, checkpoint, and richer replay semantics before adding those regions.
6. Add a function-graph asset format, editor/preview, immutable versions, package manifests, call node, dependency resolution, and end-to-end replay tests.
7. Add broader control constructs in small bounded increments, with UX tests for rewiring, invalid drafts, and understandable validation messages.

```mermaid
flowchart TD
    Types[Versioned typed contracts] --> Literals[Constants and pure operators]
    Types --> Pins[Typed node option pins]
    Literals --> Functions[Reusable function graph]
    Pins --> Functions
    Functions --> Package[Versioned portable package]
    Functions --> Calls[Typed function call node]
    Calls --> Audit[Scoped execution evidence and replay]
    Effects[Declared MCP/host effects] --> Policy[Consumer host authorization]
    Policy --> Calls
```

Related: [architecture](architecture.md), [current graph limits](conditional-graphs.md), [roadmap](roadmap.md), [agent results and budgets](agent-results-and-budgets.md), and [reusable workflows](reusable-workflows.md).
