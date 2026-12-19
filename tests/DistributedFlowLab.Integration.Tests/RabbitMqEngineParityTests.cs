using System.Text.Json;

using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Events;
using DistributedFlowLab.Domain.ValueObjects;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// The Sprint 4 exit criterion "AMQP events match real broker rules": the engine runs
/// one scenario on a real RabbitMQ broker and on the in-memory model, and the two
/// timelines must be identical — same events, order, ticks, nodes, and payloads
/// (queue depths, delivery tags, bindings). Message ids differ by construction and
/// are compared only as a correlation structure.
/// </summary>
[Collection(RabbitMqBrokerGroup.Name)]
public sealed class RabbitMqEngineParityTests
{
    private readonly RabbitMqFixture _fixture;

    public RabbitMqEngineParityTests(RabbitMqFixture fixture) => _fixture = fixture;

    private static Node NodeOf(string id, NodeType type, Dictionary<string, object?>? config = null)
        => new(id, type, id, new Position(0, 0), config);

    /// <summary>
    /// Topic routing with a non-matching binding, fan-out through an exchange-to-exchange
    /// binding, competing consumers with prefetch, an auto-ack consumer, and a
    /// default-exchange publish — every routing and delivery rule in one run.
    /// </summary>
    private static Scenario RichScenario() => Scenario.Create(
        "parity", string.Empty, "RabbitMQ",
        [
            NodeOf("orders-api", NodeType.Producer, new() { ["routingKey"] = "order.created", ["publishRatePerTick"] = 2 }),
            NodeOf("audit-api", NodeType.Producer),
            NodeOf("orders-x", NodeType.Exchange, new() { ["exchangeType"] = "topic" }),
            NodeOf("broadcast-x", NodeType.Exchange, new() { ["exchangeType"] = "fanout" }),
            NodeOf("orders", NodeType.Queue),
            NodeOf("payments", NodeType.Queue),
            NodeOf("analytics", NodeType.Queue),
            NodeOf("audit", NodeType.Queue),
            NodeOf("worker-1", NodeType.Consumer, new() { ["prefetch"] = 1, ["processingTicks"] = 2 }),
            NodeOf("worker-2", NodeType.Consumer, new() { ["prefetch"] = 1, ["processingTicks"] = 2 }),
            NodeOf("analyst", NodeType.Consumer, new() { ["ackMode"] = "auto" }),
        ],
        [
            new Edge("p1", "orders-api", "orders-x"),
            new Edge("b1", "orders-x", "orders", label: "order.*"),
            new Edge("b2", "orders-x", "payments", label: "payment.*"),
            new Edge("b3", "orders-x", "broadcast-x", label: "#"),
            new Edge("b4", "broadcast-x", "analytics"),
            new Edge("p2", "audit-api", "audit"),
            new Edge("d1", "orders", "worker-1"),
            new Edge("d2", "orders", "worker-2"),
            new Edge("d3", "analytics", "analyst"),
        ],
        DateTimeOffset.UtcNow);

    [Fact]
    public async Task Real_broker_and_in_memory_model_produce_identical_timelines()
    {
        var scenario = RichScenario();
        var (broker, connections) = _fixture.CreateBroker();
        await using var _ = broker;
        await using var __ = connections;

        var (realSimulation, real) = await new EngineHarness(broker).RunAsync(scenario, maxTicks: 8);
        var (_, model) = await new EngineHarness().RunAsync(scenario, maxTicks: 8);

        realSimulation.Status.Should().Be(SimulationStatus.Completed);
        real.Should().Contain(e => e.Type == EventTypes.AckReceived, "the run exercised the full chain");
        Project(real).Should().Equal(Project(model));
    }

    /// <summary>
    /// Everything deterministic about an event. Message ids are replaced by their
    /// order of first appearance, so the correlation structure is still compared.
    /// </summary>
    private static List<string> Project(IReadOnlyList<SimulationEvent> timeline)
    {
        var messageOrdinals = new Dictionary<Guid, int>();
        return timeline.Select(e =>
        {
            var correlation = e.Type.StartsWith("Message", StringComparison.Ordinal) || e.Type == EventTypes.AckReceived
                ? $"m{(messageOrdinals.TryGetValue(e.CorrelationId, out var n) ? n : messageOrdinals[e.CorrelationId] = messageOrdinals.Count)}"
                : "-";
            var payload = JsonSerializer.Serialize(
                e.Payload.Where(p => p.Key is not ("startedAt" or "endedAt" or "scenarioId"))
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .ToDictionary(p => p.Key, p => p.Value));
            return $"{e.Sequence}|{e.Tick}|{e.Type}|{e.SourceNodeId}|{e.TargetNodeId}|{correlation}|{payload}";
        }).ToList();
    }
}