using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Application.Dtos;
using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Events;
using DistributedFlowLab.Domain.ValueObjects;
using DistributedFlowLab.Infrastructure.Engine;
using DistributedFlowLab.Infrastructure.Engine.Messaging;
using DistributedFlowLab.Infrastructure.Events;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;
using DistributedFlowLab.Infrastructure.Persistence;

using Microsoft.Extensions.Logging.Abstractions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// One isolated, real engine pipeline — in-memory stores → sequenced emitter →
/// tick loop + behaviors over a messaging adapter — driven by an immediate
/// clock so runs are fast and deterministic (testing.md §5). The harness observes
/// the event store, not the wire.
/// </summary>
internal sealed class EngineHarness
{
    /// <param name="broker">The messaging adapter; the in-memory AMQP model when omitted.</param>
    public EngineHarness(IMessageBroker? broker = null)
    {
        Broker = broker ?? new InMemoryAmqpBroker();
        var publisher = new NoopPublisher();
        Emitter = new SequencedEventEmitter(EventStore, publisher, TimeProvider.System);
        Runner = new SimulationRunner(
            Simulations,
            Scenarios,
            [new MessageFlowBehaviorFactory(Broker, Emitter)],
            Emitter,
            new ImmediateClock(),
            publisher,
            TimeProvider.System,
            NullLogger<SimulationRunner>.Instance);
    }

    public InMemorySimulationRepository Simulations { get; } = new();

    public InMemoryScenarioRepository Scenarios { get; } = new();

    public InMemoryEventStore EventStore { get; } = new();

    public IMessageBroker Broker { get; }

    public SequencedEventEmitter Emitter { get; }

    public SimulationRunner Runner { get; }

    /// <summary>A scenario with a single unconnected node: nothing publishes, only lifecycle + ticks.</summary>
    public static Scenario IdleScenario() => Scenario.Create(
        "idle", string.Empty, string.Empty,
        [new Node("node-producer-1", Domain.Enums.NodeType.Producer, "p", new Position(0, 0))],
        [],
        DateTimeOffset.UtcNow);

    /// <summary>Creates, starts, and runs a simulation to its end; returns the simulation and its timeline.</summary>
    public async Task<(Simulation Simulation, IReadOnlyList<SimulationEvent> Timeline)> RunAsync(
        Scenario scenario, int maxTicks, int tickIntervalMs = 0)
    {
        await Scenarios.AddAsync(scenario, CancellationToken.None);
        var simulation = Simulation.Create(
            scenario.Id, new SimulationOptions(maxTicks, tickIntervalMs), DateTimeOffset.UtcNow);
        await Simulations.AddAsync(simulation, CancellationToken.None);

        // Mirror StartSimulationCommandHandler: transition, emit, run (pacing comes
        // from the immediate clock, so tickIntervalMs only affects payload math).
        simulation.Start(DateTimeOffset.UtcNow);
        await Emitter.EmitAsync(
            simulation.Id, 0, EventTypes.SimulationStarted, EventTypes.EngineSourceId,
            payload: new Dictionary<string, object?> { ["scenarioId"] = simulation.ScenarioId });

        await Runner.RunAsync(simulation.Id, CancellationToken.None);

        return (simulation, await EventStore.GetAsync(simulation.Id, 0, CancellationToken.None));
    }

    private sealed class ImmediateClock : ISimulationClock
    {
        public async Task WaitForNextTickAsync(int tickIntervalMs, CancellationToken cancellationToken)
            => await Task.Yield();
    }

    private sealed class NoopPublisher : IEventPublisher, ISimulationStatePublisher
    {
        public Task PublishAsync(SimulationEvent simulationEvent, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task PublishStateAsync(SimulationStateDto state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}