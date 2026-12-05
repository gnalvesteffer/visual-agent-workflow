# Local runtime hosting API

The repository exposes an additive DI helper for .NET 10 Generic Hosts and ASP.NET Core hosts. It registers the existing single-process development runtime. It does not add production durability, authentication or a published NuGet SDK.

```csharp
using Microsoft.Extensions.Hosting;
using VisualAgentWorkflow.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddLocalWorkflowRuntime(".local/my-service-runs");
using var host = builder.Build();
await host.StartAsync();

// Resolve LocalWorkflowRuntime for exact-revision starts, or IWorkflowClient
// and IWorkflowRunControl for ordinary invocation/observation/control.
// The host owns triggers, artifact approval, tool/provider configuration,
// run authorization, lifetime, and explicit shutdown.
```

For a complete executable invocation and stop sequence, use the [service sample](../samples/WorkflowService/README.md). The sample validates a deployment pin and dependencies before admitting a run. Low-level direct execution through `WorkflowRunner.ExecuteAsync` remains available without the helper or a hosted queue.

## Registration behavior

`AddLocalWorkflowRuntime(string journalDirectory)` registers a lazy fallback `FileRunJournal` and `IWorkflowRunStore` alias, one `LocalWorkflowRuntime`, its `IWorkflowClient` and `IWorkflowRunControl` aliases, and the same runtime as an `IHostedService`. The directory is normalized at registration and created lazily when the journal is resolved. Empty paths fail immediately. Repeated calls with the same normalized path do not add another worker; a conflicting path fails instead of silently changing storage. Directory-path equality follows platform case conventions; it does not resolve symlinks or provide cross-process locking.

Existing journal/store/runtime/client/control registrations are preserved. An explicit `IWorkflowRunStore` determines runtime storage; otherwise the existing `FileRunJournal` registration or lazy file fallback is used. See [run storage](run-storage.md) for SQLite registration and the matching read-only observer. A host that supplies alternate clients must ensure their controls and ownership match. Register host-owned `INodeToolBroker` / `IAgentNodeExecutor` services to enable those node types; there is no permissive default provider or tool grant. DI registration alone is not dependency preflight or authorization.

The optional [OpenAI provider library](model-providers.md) can supply host-owned factories; it depends on Core/AgentFramework, not Blazor/Studio, and is not automatically registered by this helper.

There is no automatic authoring catalog, SQLite database, published client, UI component, endpoint, credential lookup or live model registration. Studio explicitly adds its catalog and replaces client aliases with its publication-aware client; the service sample uses the runtime directly. Hosts must await start before accepting work, explicitly stop on shutdown, and give one runtime exclusive ownership of its run store. Pause/cancel semantics and admission bounds remain those in [run control](run-control.md).

## Optional Sequence drain bound

A production Sequence waits for every in-flight output after a failure or cancellation, so a hung executor that ignores its cancellation token holds the Sequence and the run open indefinitely. `SequenceDrainOptions(TimeSpan? abandonGrace)` lets the **host** bound that wait. Register an instance before `AddLocalWorkflowRuntime` (the runtime registers an unbounded default with `TryAddSingleton`), or pass it to the `LocalWorkflowRuntime` constructor overload that takes it as a required last parameter. Existing constructors and registrations are unchanged and behave as before.

```csharp
builder.Services.AddSingleton(new SequenceDrainOptions(TimeSpan.FromSeconds(30)));
builder.Services.AddLocalWorkflowRuntime(".local/my-service-runs");
```

The grace must be positive, finite, and at most 24 hours; `null` (the default) waits indefinitely, and invalid values throw at construction. It is one host-wide value: workflow authors and run input cannot set or override it, so it applies to every workflow the host runs, including ones with side-effecting tools. Choose it deliberately; a finite value does not know whether a slow tool call is healthy.

When the grace elapses after a failure or a host cancellation (the grace starts at the host cancel itself, so a run whose only running work ignores its token is still bounded), each output that never reported is recorded `abandoned`, the Sequence ends failed, and the run ends `run.outcome-unknown`, even if the host also cancelled it. This changes what run control reports for a cancelled run in that case. Be aware that an abandoned executor is **not stopped**:

- it keeps running in-process and its external effects may still land;
- its admission slot stays open, and quiescence is not asserted on this path;
- events it writes after the run terminal are dropped;
- reconciliation reports the abandoned output as unresolved work in the unknown-outcome state and never as resumable, so do not retry such a run on the assumption that nothing happened.

Limits: a child workflow's own Sequence does not inherit the bound, and `CheckpointWorkflowHost` and the standalone service sample build their own runners and ignore it. `WorkflowRunner` itself exposes no public option yet. See [Decision 0070](decisions/0070-bounded-array-iteration-contract.md).

### Inline Sequence in a For Each: host requirements

A For Each carrying `forEach.bodySequence` (Decision 0070) runs through `LocalWorkflowRuntime` (and so Studio) only when the host supplied a **nonzero** `SequenceDrainOptions` abandon grace (register it before `AddLocalWorkflowRuntime`, or use the constructor overload). Without one every start path (`StartRunAsync`, `StartRevisionAsync`, the parameter and start-context variants) throws `WorkflowExecutionRefusedException` (an `ArgumentException`; `Issue.Code` is `foreach.sequence.entry`) before anything is admitted or written, and the message names the setting. The exception carries the actionable message so a host can show it instead of a generic invalid-definition error. Starting paused, `PauseRunAsync`, `StepRunAsync` and `SetBreakpointsAsync` for a marked run throw the same exception type with `foreach.sequence.control`; cancel is unaffected. Checkpoint hosts, public controlled runner methods and child workflow runs still refuse a marked definition. Studio sets the grace from `WorkflowStudio:SequenceAbandonGrace` (seconds, unset by default, so marked runs are refused until a host sets it): set the environment variable `WorkflowStudio__SequenceAbandonGrace=30` or the `WorkflowStudio:SequenceAbandonGrace` key in appsettings, then restart Studio; an invalid value (not finite, zero, or over 24 hours) stops startup. Studio's **Settings** page shows the value in effect (*Run host policy*) read-only, and its For each inspector and run dialog repeat the requirement. Studio authors the marker (off by default) and plays marked runs back per item. Because the grace is host-wide, setting it also bounds a root Sequence's drain after failure or cancellation. A host must **read reconciliation, not run status,** for an abandoned item: the run ends `run.outcome-unknown` and reconciliation reports `UnresolvedWork` (the abandoned Sequence output, the Agent node and its model call) with `CanResume` false. Rolling a host back across marked workflows is unsafe; see the [roadmap](roadmap.md) release note.

## Consumption and distribution contract

Today, consume reviewed source using project references at a pinned repository commit and the committed SDK/package lockfiles. The sample is included in solution restore/build and CI verification. No Visual Agent Workflow package is published or declared stable by this milestone; do not assume the project assembly names identify available NuGet releases.

| Project | Role and dependency boundary |
| --- | --- |
| Core | Portable definitions, revisions, package/layout contracts and client interfaces; no infrastructure dependencies |
| AgentFramework | Real framework execution adapter; depends inward on Core |
| Providers.OpenAI | Optional host-configured Chat Completions factories; depends inward on Core and AgentFramework |
| Mcp | Host-registered MCP broker and development fixtures; depends inward on Core |
| Observation.Http | Optional bounded read-only HTTP observer; depends only on Core |
| Hosting | Optional local runtime/journal and separate SQLite catalog; currently carries ASP.NET Core and SQLite transitively |
| Blazor | Optional reusable editor/viewer components; depends only on Core |
| Studio | Development composition app; unnecessary for service execution |

The hosting helper is additive: existing constructors and direct execution signatures continue to work. Workflow definition, layout, package and catalog schemas remain unchanged. The optional run database has its own schema version; file snapshots have an explicit legacy read path. See [storage compatibility](run-storage.md). Deployments retain exact revision/content identities; DI registration does not create publication lineage or silently upgrade artifacts. Published-library versioning, package metadata/licensing decisions, compatibility baselines, minimal worker dependency separation, local package-consumer verification and release automation remain prerequisites for a supported NuGet distribution. External package publication is a separate release action.

## Verified scope

Registration tests cover lazy creation, client/worker identity, duplicate registration, conflicting/empty paths, host overrides and Generic Host shutdown of a paused continuation. The standalone smoke check runs direct/queued pure and MCP artifacts without Studio; Studio's API/browser/control checks verify the same registration path in the IDE. These tests do not establish distributed coordination, crash recovery, request authentication, live-provider reliability or multi-tenant isolation.

## Explicit deterministic checkpoint host

`CheckpointWorkflowHost` is independent of this DI helper and queue. It requires SQLite and admits deterministic graphs only, saving native framework state and explicitly resuming an exact saved suspension in a new host. Built-in ordinary/checkpoint hosts honor the same local exclusive owner handle. See [checkpoint recovery](checkpoint-recovery.md); the helper does not enable it automatically.

## Optional observation endpoint

Runtime registration alone still maps no endpoints. Hosts can explicitly register an `IWorkflowRunObserver` and call `MapWorkflowObservation` with a named authorization policy. The API is read-only and separate from workflow control. See [consumer observation](observation.md).

## Optional approval capability

Local-runtime registration now also supplies `IWorkflowApprovalClient` as an alias of the same worker, preserving existing host registrations. `LocalWorkflowRuntime` has a trusted decision overload accepting a server-derived actor. Direct adapter execution without a coordinator cannot auto-approve a workflow. The existing sample direct mode has no approval coordinator; approval-enabled consumers must use the controlled runtime or implement the trusted gate. See [approvals](approvals.md). `LocalWorkflowRuntime` also implements the optional `IWorkflowApprovalPayloadReader`, registered by the same helper; it returns an exact input only when the experimental, default-off `ProtectApprovalPayloads` option is on (register an `ApprovalPayloadProtectionOptions` before `AddLocalWorkflowRuntime`), and the host must authorize its callers.

## Optional operation start shim

`WorkflowStartRequestValidator.Validate` (Core, pure) resolves a named interface operation against a `WorkflowInterfaceImplementationRevision`, checks the interface id and revision pin (and an optional implementation pin), and validates a bounded JSON object of named fields against the operation's declared `Inputs` (missing, unknown, duplicate, wrong type, oversize, invalid or hostile ids, too-deep JSON). It returns typed errors or the mapped entry input: a compact JSON object of every declared field in declared order, at most 16,384 characters, valid for the JSON Input node that every schema-1.1 operation binds to. `LocalWorkflowRuntime.StartOperationAsync(request, implementation, actor, requestId)` (Hosting extension) validates, then calls the existing `StartRevisionAsync` with the pinned workflow revision and that input. A rejected request starts no run and returns `Started == false` with the errors.

An operation start records a header-level `WorkflowStartContext` (schema, interface id and revision, implementation revision, operation id, optional request id and actor) in the run header via the optional `IStartContextWorkflowRunStore` capability (`FileRunJournal` and `SqliteWorkflowRunStore` implement it); a store without it makes `StartOperationAsync` throw `NotSupportedException` before anything is written. Nothing is added to events, the Started event or checkpoints, and no hash covers it. `actor` and `requestId` are host-asserted, unauthenticated labels (1-128 characters, no control characters, refused with `invalid_actor` / `invalid_request_id` before anything is written) and are never used for authorization; `requestId` is a correlation label only, with no idempotency or dedupe. The input is not hashed or summarized. Authorization stays with the host. See [run storage](run-storage.md) for the older-reader behaviour. Schema-1.0 operations (no declared fields) are rejected with `no_field_contract`. See [Decision 0080](decisions/0080-events-and-custom-entry-points.md) for what remains deferred.
