using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Agents.AI.Workflows;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.AgentFramework;

/// <summary>The request a latent Wait posts to its port. The id is the host's unique wait id for this invocation.</summary>
internal sealed record LatentWaitPortRequest(string WaitId);

/// <summary>The response the run loop sends to a port once the host has claimed the wait as elapsed.</summary>
internal sealed record LatentWaitPortResponse(string WaitId);

/// <summary>
/// The latent loop read a stopping halt: the host stopped, cancelled or disposed the run. It is a cancel OUTCOME in its own right, never a
/// failure. The host's cancellation token may not be cancelled yet when the halt is read (the host flags the stop under its lock and cancels the
/// token a moment later), so the runner maps this type to the same Cancelled terminal as a cancelled token instead of testing the token alone.
/// </summary>
internal sealed class LatentRunStoppedException(CancellationToken token) : OperationCanceledException("The latent run was stopped.", token);

public sealed partial class WorkflowRunner
{
    /// <summary>The named refusal of a run whose definition holds a latent Wait but whose host gate cannot run one (Decision 0081, 2026-12-05).</summary>
    private static readonly string LatentWaitUnsupportedMessage =
        $"{WorkflowLatentWaitCodes.Unsupported}: this workflow contains a latent Wait, but the host did not provide a latent-wait coordinator (IWorkflowLatentWaitGate). Latent waits fail closed: run it through a host that supports them, such as LocalWorkflowRuntime.";

    /// <summary>Top-level Wait nodes whose authored mode is latent. A cheap, closure-free read of the definition being built.</summary>
    internal static ImmutableArray<string> LatentWaitNodeIds(WorkflowDefinition definition) =>
        definition.Nodes is null ? []
        : [.. definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Wait &&
                string.Equals(entry.Value.Wait?.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal))
            .Select(entry => entry.Key).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Run-local state for latent Waits (Decision 0081, 2026-12-05, c1 halt-then-send). One request port per latent Wait node, the requests the
    /// stream has shown, the responses sent and not yet consumed, and the single async lock under which a response is claimed-and-sent. Timers
    /// never reach this object: they only signal the gate, and the run loop sends only after it has read a quiescent halt.
    /// </summary>
    internal sealed class LatentWaitRuntime
    {
        private const string PortPrefix = "latent-wait-port:";
        private readonly Dictionary<string, RequestPort> ports = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ExternalRequest> observed = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> parked = new(StringComparer.Ordinal);
        private readonly HashSet<string> sent = new(StringComparer.Ordinal);
        private readonly HashSet<string> sentUnconsumed = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim sendLock = new(1, 1);
        private bool closed;
        private int sends;

        public LatentWaitRuntime(IWorkflowLatentWaitGate gate, IEnumerable<string> nodeIds)
        {
            ArgumentNullException.ThrowIfNull(gate);
            Gate = gate;
            foreach (var nodeId in nodeIds)
                ports[nodeId] = RequestPort.Create<LatentWaitPortRequest, LatentWaitPortResponse>(PortPrefix + nodeId);
        }

        public IWorkflowLatentWaitGate Gate { get; }

        public IReadOnlyCollection<string> NodeIds => ports.Keys;

        /// <summary>Total responses sent by this run (a test seam for the claim-once guarantees).</summary>
        public int SendCount => Volatile.Read(ref sends);

        public RequestPort PortFor(string nodeId) => ports[nodeId];

        public static string ContinuationId(string nodeId) => "latent-wait-continue:" + nodeId;

        /// <summary>Called by the Wait executor when it parks: the wait id the host issued and the node that owns it.</summary>
        public void RegisterParked(string key, string nodeId)
        {
            if (!parked.TryAdd(key, nodeId)) throw new InvalidOperationException("A latent wait id was registered twice.");
        }

        /// <summary>Called by the continuation executor when its response arrives. Throws for a response no parked wait owns.</summary>
        public void Consume(string key)
        {
            if (!parked.TryRemove(key, out _))
                throw new InvalidOperationException("A latent wait response arrived that no parked wait owns.");
            lock (sentUnconsumed) sentUnconsumed.Remove(key);
        }

        /// <summary>Reads the stream: remembers each latent request the framework reports pending.</summary>
        public void Observe(WorkflowEvent evt)
        {
            if (evt is RequestInfoEvent { Request: { } request } && request.PortInfo.PortId.StartsWith(PortPrefix, StringComparison.Ordinal))
                observed[request.RequestId] = request;
        }

        /// <summary>Test seam: record a request as the stream would have shown it.</summary>
        internal void ObserveRequest(ExternalRequest request) => observed[request.RequestId] = request;

        /// <summary>
        /// An idle halt (no request pending) with a latent wait still registered as parked means the wait can never be answered and its node can
        /// never complete. It must be a loud, named fault, never a silent success that drops the wait.
        /// </summary>
        public void ThrowIfParked()
        {
            var count = parked.Count;
            if (count > 0)
                throw new InvalidOperationException(
                    $"latent.parked-at-idle: the run went idle with {count} latent wait(s) still parked and no pending request; the run cannot make progress.");
        }

        /// <summary>Test seam: ids sent and never consumed.</summary>
        internal IReadOnlyCollection<string> SentUnconsumed { get { lock (sentUnconsumed) return [.. sentUnconsumed]; } }

        /// <summary>
        /// At a quiescent halt every response sent since the previous halt must have been consumed by its continuation. A response nothing
        /// consumed would leave the wait elapsed and its node never completed, so it faults the run instead of idling silently.
        /// </summary>
        public void ThrowIfSentUnconsumed()
        {
            string[] leftover;
            lock (sentUnconsumed) leftover = [.. sentUnconsumed];
            if (leftover.Length > 0)
                throw new InvalidOperationException(
                    $"A latent wait response was sent but no continuation consumed it ({leftover.Length} unconsumed); the run cannot make progress.");
        }

        /// <summary>
        /// Builds the one response for a claimed wait, refusing anything that is not exactly the parked wait's own request: an unknown id, a
        /// wait already answered, a request the stream never showed, or a request from another node's port.
        /// </summary>
        public ExternalResponse BuildResponse(string key)
        {
            if (!parked.TryGetValue(key, out var nodeId)) throw new InvalidOperationException("A latent wait response was requested for an unknown wait.");
            if (sent.Contains(key)) throw new InvalidOperationException("A latent wait response was already sent.");
            if (!observed.TryGetValue(key, out var request)) throw new InvalidOperationException("A latent wait response was requested before its request was observed.");
            if (!string.Equals(request.PortInfo.PortId, PortPrefix + nodeId, StringComparison.Ordinal))
                throw new InvalidOperationException("A latent wait response does not match its originating port.");
            return request.CreateResponse(new LatentWaitPortResponse(key));
        }

        /// <summary>Ends the run's sending: after this no response is ever sent (the run may be about to be disposed).</summary>
        public async ValueTask CloseAsync()
        {
            await sendLock.WaitAsync();
            try { closed = true; }
            finally { sendLock.Release(); }
        }

        /// <summary>
        /// Claims due waits at a quiescent halt and sends each response, under one lock so a claim and its send are one step, behind a liveness
        /// check so nothing is sent after the run ended. Waits for the next signal (a timer, stop, cancel or resume) when nothing is due. Returns
        /// false when the run ended while waiting (the caller falls through to its post-loop block).
        /// </summary>
        public async ValueTask<bool> SendDueAsync(Func<ExternalResponse, ValueTask> send, CancellationToken observationToken, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(observationToken, cancellationToken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (observationToken.IsCancellationRequested) return false;
                await sendLock.WaitAsync(linked.Token);
                try
                {
                    if (closed) return false;
                    // Checked again under the lock: an abandon that landed while this loop waited for the lock must not rebalance the gate or
                    // claim a wait (the gate read is the single rebalance point). The gate has no other observer of the abandon.
                    if (observationToken.IsCancellationRequested) return false;
                    var halt = Gate.ReadQuiescentHalt();
                    // A host cancel is a cancel outcome in its own right: the host token may not be cancelled yet (see LatentRunStoppedException).
                    if (halt.Stopping)
                    {
                        if (halt.Cancelled) throw new LatentRunStoppedException(cancellationToken);
                        // An owner dispose is not a cancel: the host never cancels the token, the waits settled interrupted, and the run ends Failed.
                        throw new OperationCanceledException(cancellationToken);
                    }
                    if (halt.Due.Count > 0)
                    {
                        foreach (var waitId in halt.Due)
                        {
                            var key = waitId.ToString("N");
                            var response = BuildResponse(key);
                            lock (sentUnconsumed) sentUnconsumed.Add(key);
                            sent.Add(key);
                            Interlocked.Increment(ref sends);
                            await send(response);
                        }
                        return true;
                    }
                    if (halt.Pending == 0)
                        throw new InvalidOperationException("The run is waiting on a request that no latent Wait owns.");
                }
                finally { sendLock.Release(); }
                try { await Gate.WhenLatentSignalAsync(linked.Token); }
                catch (OperationCanceledException) when (observationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { return false; }
            }
        }
    }

    /// <summary>
    /// The latent segment loop (Decision 0081, 2026-12-05, c1). Each pass consumes one stream segment up to a halt. A halt with nothing pending
    /// (or an ended run) leaves the loop, so the caller's shared post-loop block runs exactly once. A halt with waits parked is a mid-run halt and
    /// never selects an output or reports a missing one: the loop claims what is due, sends it, and starts the next segment. Still-parked waits
    /// are settled before the caller records a terminal event.
    /// </summary>
    internal static async Task<(GraphMessage? Output, GraphMessage? ActivationBreakOutput)> ConsumeLatentSegmentsAsync(
        LatentWaitRuntime latent, Func<IAsyncEnumerable<WorkflowEvent>> watchSegment, Func<ValueTask<RunStatus>> readStatus,
        Func<ExternalResponse, ValueTask> send, CancellationToken observationToken, CancellationToken cancellationToken)
    {
        GraphMessage? output = null;
        GraphMessage? breakOutput = null;
        var failed = false;
        var stopped = false;
        try
        {
            while (true)
            {
                var (segmentOutput, segmentBreak) = await ConsumeSegmentEventsAsync(watchSegment(), cancellationToken, latent.Observe);
                if (segmentBreak is not null) breakOutput = segmentBreak;
                if (segmentOutput is not null && breakOutput is null) output = segmentOutput;
                // A cancelled or abandoned run ends the loop; the shared post-loop block reports it.
                if (cancellationToken.IsCancellationRequested || observationToken.IsCancellationRequested) break;
                if (await readStatus() != RunStatus.PendingRequests)
                {
                    // Idle: nothing is parked, so this is the final halt. A response nothing consumed is a fault, not silence.
                    latent.ThrowIfSentUnconsumed();
                    latent.ThrowIfParked();
                    break;
                }
                latent.ThrowIfSentUnconsumed();
                if (!await latent.SendDueAsync(send, observationToken, cancellationToken)) break;
            }
        }
        catch (LatentRunStoppedException) { stopped = true; throw; }
        catch (Exception) when (MarkFailed(ref failed)) { throw; }
        finally
        {
            await latent.CloseAsync();
            latent.Gate.SettleLatentWaits(cancellationToken.IsCancellationRequested || stopped ? WorkflowLatentSettlement.Cancelled
                : failed && !observationToken.IsCancellationRequested ? WorkflowLatentSettlement.SiblingFailed
                : WorkflowLatentSettlement.RunEnded);
        }
        return (output, breakOutput);
    }

    /// <summary>Handles the response of a latent Wait's port and delegates to the Wait executor that parked it.</summary>
    private sealed class LatentWaitContinuationExecutor(string id, Func<ExternalResponse, CancellationToken, ValueTask<GraphMessage>> handle)
        : Executor<ExternalResponse, GraphMessage>(id, declareCrossRunShareable: true)
    {
        public override ValueTask<GraphMessage> HandleAsync(ExternalResponse message, IWorkflowContext context,
            CancellationToken cancellationToken = default) => handle(message, cancellationToken);
    }

    private static bool MarkFailed(ref bool failed)
    {
        failed = true;
        return false;
    }
}
