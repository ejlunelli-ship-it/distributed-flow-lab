using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Events;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// Exercises the real engine pipeline (stores → sequenced emitter → tick loop)
/// with an immediate clock, proving the Sprint 1 exit criteria: lifecycle +
/// TickAdvanced events in order, gap-free monotonic sequence, and identical
/// event streams across runs (testing.md §5, NFR-8).
/// </summary>
public sealed class EngineDeterminismTests
{
    /// <summary>Runs an idle scenario (lifecycle + ticks only) to completion in a fresh pipeline.</summary>
    private static async Task<IReadOnlyList<SimulationEvent>> RunIdleToCompletionAsync(int maxTicks)
    {
        var (simulation, timeline) = await new EngineHarness().RunAsync(EngineHarness.IdleScenario(), maxTicks);
        simulation.Status.Should().Be(SimulationStatus.Completed);
        return timeline;
    }

    [Fact]
    public async Task Run_emits_lifecycle_and_tick_events_in_order_with_gap_free_sequence()
    {
        const int maxTicks = 10;
        var timeline = await RunIdleToCompletionAsync(maxTicks);

        // Shape: SimulationStarted, TickAdvanced ×10, SimulationCompleted.
        timeline.Should().HaveCount(maxTicks + 2);
        timeline[0].Type.Should().Be(EventTypes.SimulationStarted);
        timeline[^1].Type.Should().Be(EventTypes.SimulationCompleted);
        timeline.Skip(1).Take(maxTicks).Should().OnlyContain(e => e.Type == EventTypes.TickAdvanced);

        // Monotonic, gap-free sequence starting at 0 (ADR-009).
        timeline.Select(e => e.Sequence).Should().BeEquivalentTo(
            Enumerable.Range(0, timeline.Count).Select(i => (long)i),
            options => options.WithStrictOrdering());

        // Ticks advance 1..maxTicks in order; completion is stamped with the final tick.
        timeline.Skip(1).Take(maxTicks).Select(e => e.Tick).Should().BeEquivalentTo(
            Enumerable.Range(1, maxTicks),
            options => options.WithStrictOrdering());
        timeline[^1].Tick.Should().Be(maxTicks);
    }

    [Fact]
    public async Task Two_runs_of_the_same_scenario_produce_identical_event_streams()
    {
        const int maxTicks = 25;
        var first = await RunIdleToCompletionAsync(maxTicks);
        var second = await RunIdleToCompletionAsync(maxTicks);

        // The deterministic projection of the envelope must match exactly
        // (identity fields — eventId, occurredAt, traceId — legitimately differ).
        var projection = (IReadOnlyList<SimulationEvent> events) =>
            events.Select(e => (e.Sequence, e.Tick, e.Type, e.SourceNodeId, e.TargetNodeId)).ToList();

        projection(second).Should().Equal(projection(first));
    }

    [Fact]
    public async Task Envelope_carries_all_canonical_fields()
    {
        var timeline = await RunIdleToCompletionAsync(3);

        timeline.Should().AllSatisfy(e =>
        {
            e.EventId.Should().NotBeEmpty();
            e.SimulationId.Should().NotBeEmpty();
            e.SourceNodeId.Should().Be(EventTypes.EngineSourceId);
            e.CorrelationId.Should().NotBeEmpty();
            e.TraceId.Should().NotBeEmpty();
            e.OccurredAt.Should().BeAfter(DateTimeOffset.MinValue);
            e.Payload.Should().NotBeNull();
        });
    }
}