using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070 slice (b) enablement review, increment 1 (output-activation accounting option 1): on the internal
/// barrier plan an iteration is charged one pass plus one per Sequence output. Production plans charge one pass.
/// Nothing here enables the shape: validation and the runner still refuse it.
/// </summary>
public sealed class SequenceBarrierPassChargeTests
{
    private const int Limit = WorkflowJsonArrayLimits.MaximumItems;

    private static WorkflowRunner.StructuredActivationFrameOwner BarrierOwner(WorkflowRunBudget budget,
        out WorkflowDefinition definition)
    {
        definition = SequenceBodyLocalBarrierEdgeTableTests.BarrierWorkflow();
        Assert.True(StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier(definition, out var plan, out _));
        return new WorkflowRunner.StructuredActivationFrameOwner(plan, null, definition, runBudget: budget);
    }

    private static void AssertPassPoolRefusal(Action action)
    {
        var exception = Assert.ThrowsAny<InvalidOperationException>(action);
        Assert.Contains("body-pass limit", exception.Message);
    }

    [Fact]
    public void A_barrier_pass_draws_one_pass_plus_one_per_output_in_one_atomic_reservation()
    {
        var budget = new WorkflowRunBudget(maximumBodyPasses: 7);
        using var owner = BarrierOwner(budget, out _);

        owner.CreateBodyPass("each", 1, Limit, "a", ImmutableSortedDictionary<string, string>.Empty, null);
        owner.CreateBodyPass("each", 2, Limit, "b", ImmutableSortedDictionary<string, string>.Empty, null);
        Assert.Equal(6, budget.Reservation.BodyPassesUsed);
        Assert.Equal(2, owner.LoopActivations);

        // 6 + 3 > 7: refused as a pass-pool failure, and nothing partial is left behind.
        AssertPassPoolRefusal(() =>
            owner.CreateBodyPass("each", 3, Limit, "c", ImmutableSortedDictionary<string, string>.Empty, null));
        Assert.Equal(6, budget.Reservation.BodyPassesUsed);
        Assert.Equal(2, owner.LoopActivations);
    }

    [Fact]
    public void The_run_pass_pool_admits_exactly_the_planned_maximum_number_of_barrier_iterations()
    {
        // The array item cap (64) binds before the default 1,024-pass pool, so use a smaller pool to reach the charge.
        var budget = new WorkflowRunBudget(maximumBodyPasses: 100);
        using var owner = BarrierOwner(budget, out _);
        var expected = owner.Plan!.MaximumIterationsWithinPassBudget("each", 100);
        Assert.Equal(33, expected);

        var admitted = 0;
        for (var index = 1; index <= Limit; index++)
        {
            try { owner.CreateBodyPass("each", index, Limit, "x", ImmutableSortedDictionary<string, string>.Empty, null); }
            catch (InvalidOperationException exception) when (exception.Message.Contains("body-pass limit")) { break; }
            admitted++;
        }

        Assert.Equal(expected, admitted);
        Assert.Equal(99, budget.Reservation.BodyPassesUsed);
    }

    [Fact]
    public void A_restored_barrier_pass_is_charged_like_a_new_one()
    {
        var budget = new WorkflowRunBudget(maximumBodyPasses: 4);
        using var owner = BarrierOwner(budget, out _);
        var frame = new WorkflowRunner.StructuredActivationFrame(Guid.NewGuid(), null, "each", 1, "a",
            ImmutableSortedDictionary<string, string>.Empty);

        owner.RegisterRestoredPass(frame);

        Assert.Equal(3, budget.Reservation.BodyPassesUsed);
        AssertPassPoolRefusal(() => owner.RegisterRestoredPass(frame));
        Assert.Equal(3, budget.Reservation.BodyPassesUsed);
    }

    [Fact]
    public void An_ordinary_plan_still_charges_one_pass_per_iteration()
    {
        var budget = new WorkflowRunBudget(maximumBodyPasses: 2);
        var definition = SequenceBodyLocalBarrierEdgeTableTests.BarrierWorkflow();
        // No plan (the production Sequence/ordinary path with a null plan) charges one pass.
        using var owner = new WorkflowRunner.StructuredActivationFrameOwner(null, null, definition, runBudget: budget);

        owner.CreateBodyPass("each", 1, Limit, "a", ImmutableSortedDictionary<string, string>.Empty, null);
        owner.CreateBodyPass("each", 2, Limit, "b", ImmutableSortedDictionary<string, string>.Empty, null);

        Assert.Equal(2, budget.Reservation.BodyPassesUsed);
        AssertPassPoolRefusal(() =>
            owner.CreateBodyPass("each", 3, Limit, "c", ImmutableSortedDictionary<string, string>.Empty, null));
    }
}
