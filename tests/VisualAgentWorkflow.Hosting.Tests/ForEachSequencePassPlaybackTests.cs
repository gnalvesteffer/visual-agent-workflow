using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070 increment 3: per-item playback of a marked For Each's Sequence. The events copy the shape the runner records
/// (Sequence lifecycle on the Sequence node in the pass scope <c>each/N</c>, one settlement per output; an abandoned output ends the pass
/// <c>sequence.failed</c> and the iteration <c>outcome-unknown</c>). Evidence is read, never inferred.
/// </summary>
public sealed class ForEachSequencePassPlaybackTests
{
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static WorkflowDefinition Definition() => GraphEditing.SetForEachBodySequence(WorkflowChildExtractionFlowTests.InlineParent(), "each", true);

    /// <summary>How each output of a pass ended: completed, failed, cancelled, abandoned, or null for not dispatched yet.</summary>
    private static List<ExecutionEvent> Passes(RunHeader header, params string?[][] outcomesPerPass)
    {
        var list = new List<ExecutionEvent>();
        long sequence = 0;
        list.Add(new(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.Started));
        for (var pass = 1; pass <= outcomesPerPass.Length; pass++)
        {
            var scope = $"each/{pass}";
            var invocation = Guid.NewGuid();
            ExecutionEvent Lifecycle(string kind, SequenceLifecycleEvidence evidence) => new(header.RunId, header.RevisionId, ++sequence, Recorded, kind,
                "sequence", invocation, evidence.ConnectionId, SequenceEvidence.Serialize(evidence)) { ScopeId = scope };
            list.Add(new(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.LoopIterationStarted, "each", Guid.NewGuid(), null,
                $"{{\"iteration\":{pass},\"maximumIterations\":3}}") { ScopeId = scope });
            list.Add(Lifecycle(ExecutionEventKinds.SequenceStarted, new(invocation, "sequence", null, null, null, null)));
            var outputs = new[] { ("first", "sequence-first"), ("second", "sequence-second") };
            var activations = outputs.Select(_ => Guid.NewGuid()).ToArray();
            var outcomes = outcomesPerPass[pass - 1];
            for (var ordinal = 0; ordinal < outcomes.Length; ordinal++)
                list.Add(Lifecycle(ExecutionEventKinds.SequenceOutputDispatched, new(invocation, "sequence", outputs[ordinal].Item1, ordinal, activations[ordinal], outputs[ordinal].Item2)));
            for (var ordinal = 0; ordinal < outcomes.Length; ordinal++)
            {
                var kind = outcomes[ordinal] switch
                {
                    "completed" => ExecutionEventKinds.SequenceOutputCompleted,
                    "failed" => ExecutionEventKinds.SequenceOutputFailed,
                    "cancelled" => ExecutionEventKinds.SequenceOutputCancelled,
                    "abandoned" => ExecutionEventKinds.SequenceOutputAbandoned,
                    _ => null
                };
                if (kind is not null)
                    list.Add(Lifecycle(kind, new(invocation, "sequence", outputs[ordinal].Item1, ordinal, activations[ordinal], outputs[ordinal].Item2)));
            }
            if (outcomes.All(outcome => outcome == "completed") && outcomes.Length == 2)
                list.Add(Lifecycle(ExecutionEventKinds.SequenceCompleted, new(invocation, "sequence", null, null, null, null)));
            else if (outcomes.All(outcome => outcome is not null) && outcomes.Any(outcome => outcome is "failed" or "abandoned"))
                list.Add(Lifecycle(ExecutionEventKinds.SequenceFailed, new(invocation, "sequence", null, null, null, null)));
            else if (outcomes.All(outcome => outcome is "cancelled"))
                list.Add(Lifecycle(ExecutionEventKinds.SequenceCancelled, new(invocation, "sequence", null, null, null, null)));
            if (outcomes.Any(outcome => outcome == "abandoned"))
                list.Add(new(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.LoopIterationCompleted, "each", Guid.NewGuid(), null,
                    $"{{\"iteration\":{pass},\"outcome\":\"outcome-unknown\"}}") { ScopeId = scope });
            else if (outcomes.Length == 2 && outcomes.All(outcome => outcome == "completed"))
                list.Add(new(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.LoopIterationCompleted, "each", Guid.NewGuid(), null,
                    $"{{\"iteration\":{pass}}}") { ScopeId = scope });
        }
        return list;
    }

    private static RunHeader Header(WorkflowDefinition definition) =>
        new(Guid.NewGuid(), Guid.NewGuid(), null, "test", Recorded, "unvalidated", definition, "in");

    private static async Task<string> Render<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    private static Task<string> Playback(WorkflowDefinition definition, IEnumerable<ExecutionEvent> events, bool detailed) => Render<SequencePassPlayback>(new()
    {
        [nameof(SequencePassPlayback.Definition)] = definition,
        [nameof(SequencePassPlayback.Events)] = events,
        [nameof(SequencePassPlayback.NodeId)] = "sequence",
        [nameof(SequencePassPlayback.Detailed)] = detailed
    });

    private static string Text(string html) => System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " "));

    private static string[] Completed => ["completed", "completed"];

    // ---- Reader ----

    [Fact]
    public void The_reader_groups_the_sequence_evidence_per_item_in_item_order_and_ignores_other_scopes_and_nodes()
    {
        var definition = Definition();
        var header = Header(definition);
        var events = Passes(header, Completed, Completed, Completed);
        events.Add(events[1] with { Sequence = 900, NodeId = "other" }); // another node in a pass scope
        events.Reverse(); // order of arrival must not matter

        var runs = SequencePassEvidenceReader.Read(definition, events, "sequence");

        Assert.Equal([("each/1", 1), ("each/2", 2), ("each/3", 3)], runs.Select(run => (run.ScopeId, run.Item)).Select(pair => (pair.ScopeId, pair.Item!.Value)));
        Assert.All(runs, run => Assert.Equal("completed", run.Snapshot!.Status));
        Assert.All(runs, run => Assert.Equal(["first", "second"], run.Snapshot!.Outputs.Select(output => output.OutputId)));
    }

    [Fact]
    public void The_reader_reads_only_for_each_pass_scopes_not_loop_passes_or_the_root()
    {
        var definition = Definition();
        var header = Header(definition);
        var inEach = Passes(header, Completed);
        var asLoop = inEach.Select(evt => evt with { ScopeId = evt.ScopeId == "each/1" ? "sequence/1" : evt.ScopeId }).ToList(); // "sequence" is not an iterator
        var atRoot = inEach.Select(evt => evt with { ScopeId = null }).ToList();

        Assert.Empty(SequencePassEvidenceReader.Read(definition, asLoop, "sequence"));
        Assert.Empty(SequencePassEvidenceReader.Read(definition, atRoot, "sequence"));
    }

    [Fact]
    public void An_abandoned_output_makes_its_pass_outcome_unknown_and_a_plain_failure_stays_failed()
    {
        var definition = Definition();
        var runs = SequencePassEvidenceReader.Read(definition, Passes(Header(definition), Completed, ["completed", "abandoned"], ["failed", "completed"]), "sequence");

        Assert.Equal(["Completed", "Outcome unknown", "Failed"], runs.Select(SequencePassEvidenceReader.PassLabel));
        Assert.Equal([false, true, false], runs.Select(run => run.HasUnknownOutcome));
    }

    // ---- Component ----

    [Fact]
    public async Task Three_completed_passes_render_per_item_with_each_output_completed()
    {
        var definition = Definition();
        var html = await Playback(definition, Passes(Header(definition), Completed, Completed, Completed), detailed: true);
        var text = Text(html);

        Assert.Contains("aria-label=\"Sequence per-item playback\"", html);
        Assert.Contains("data-sequence-passes=\"3\"", html);
        Assert.Contains("Runs once per item. 3 items recorded at this position: 3 completed.", text);
        Assert.Equal(3, Regex.Matches(html, "<li class=\"vaw-sequence-pass is-completed\"").Count);
        Assert.Equal(6, Regex.Matches(html, "vaw-sequence-path is-completed").Count);
        Assert.Contains("Item 1", text);
        Assert.Contains("Item 3", text);
        Assert.Contains("each/2", text);
        Assert.Contains("sequence-second", text); // the route's dispatch connection id
        Assert.DoesNotContain("Outcome unknown", text);
    }

    [Fact]
    public async Task An_abandoned_pass_is_outcome_unknown_with_the_read_reconciliation_guidance_in_both_the_card_and_the_inspector()
    {
        var definition = Definition();
        var events = Passes(Header(definition), Completed, ["completed", "abandoned"]);

        foreach (var detailed in new[] { false, true })
        {
            var text = Text(await Playback(definition, events, detailed));
            Assert.Contains("Outcome unknown. The host stopped waiting for an abandoned output after the abandon grace", text);
            Assert.Contains("Read run reconciliation, not run status.", text);
            Assert.Contains("1 completed, 1 outcome unknown", text);
        }
        var inspector = await Playback(definition, events, true);
        Assert.Contains("vaw-sequence-path is-abandoned", inspector);
        Assert.Matches(new Regex("is-abandoned\">\\s*<span class=\"vaw-sequence-path-label\">Transform</span>\\s*<span class=\"vaw-sequence-path-state\">Outcome unknown</span>", RegexOptions.Singleline), inspector);
        // The card is a summary: it does not list outputs.
        Assert.DoesNotContain("vaw-sequence-path ", await Playback(definition, events, false));
    }

    [Fact]
    public async Task A_failed_pass_a_cancelled_pass_and_a_pass_still_running_are_each_labelled_from_the_events()
    {
        var definition = Definition();
        var events = Passes(Header(definition), ["failed", "completed"], ["cancelled", "cancelled"], ["completed", null]);

        var text = Text(await Playback(definition, events, true));

        Assert.Contains("3 items recorded at this position: 1 cancelled, 1 failed, 1 in progress.", text);
        Assert.Contains("Item 1 · Failed", text);
        Assert.Contains("Item 2 · Cancelled", text);
        Assert.Contains("Item 3 · In progress", text);
        Assert.DoesNotContain("Outcome unknown", text);
    }

    [Fact]
    public async Task A_pass_that_cannot_be_read_is_reported_beside_the_readable_ones_not_hidden()
    {
        var definition = Definition();
        var header = Header(definition);
        var events = Passes(header, Completed, Completed);
        events.AddRange(Passes(header, Completed).Skip(1).Select(evt => evt with { Sequence = evt.Sequence + 500, ScopeId = "each/2" })); // a second invocation in scope each/2

        var html = await Playback(definition, events, true);

        Assert.Contains("Item 1 · Completed", Text(html));
        Assert.Contains("Item 2 · Unreadable", Text(html));
        Assert.Contains("could not be read as one complete run", Text(html));
    }

    [Fact]
    public async Task Nothing_renders_when_the_sequence_has_no_pass_scoped_evidence()
    {
        var definition = Definition();
        var html = await Playback(definition, [new ExecutionEvent(Guid.NewGuid(), Guid.NewGuid(), 1, Recorded, ExecutionEventKinds.Started)], true);

        Assert.DoesNotContain("vaw-sequence-playback", html);
    }

    // ---- Run viewer and Loop activations ----

    [Fact]
    public async Task The_run_viewer_shows_per_item_playback_on_the_sequence_node_for_a_marked_run_and_the_loop_activations_name_the_abandoned_item()
    {
        var definition = Definition();
        var header = Header(definition);
        var snapshot = new RunSnapshot(header, [.. Passes(header, Completed, Completed, ["completed", "abandoned"])]);

        var html = await Render<WorkflowRunViewer>(new() { [nameof(WorkflowRunViewer.Snapshot)] = snapshot });
        var text = Text(html);

        Assert.Contains("aria-label=\"Sequence per-item playback\"", html);
        Assert.Contains("3 items recorded at this position: 2 completed, 1 outcome unknown.", text);
        Assert.Contains("Loop activations (3)", text);
        Assert.Contains("Sequence sequence · Outcome unknown:", text);
        Assert.Contains("Agent completed; Transform outcome unknown", text);
        Assert.Contains("Read run reconciliation, not run status.", text);
    }
}
