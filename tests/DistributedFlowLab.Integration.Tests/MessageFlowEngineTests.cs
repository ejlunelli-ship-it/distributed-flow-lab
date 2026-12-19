using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Events;
using DistributedFlowLab.Domain.ValueObjects;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// The engine executing a RabbitMQ topology end to end (Sprint 4 — RabbitMQ
/// messaging semantics). Each test states the acceptance criterion of
/// rabbitmq.md it proves, asserted on the real ordered timeline.
/// </summary>
public sealed class MessageFlowEngineTests
{
    private static Node NodeOf(string id, NodeType type, Dictionary<string, object?>? config = null)
        => new(id, type, id, new Position(0, 0), config);

    private static Scenario ScenarioOf(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges)
        => Scenario.Create("messaging", string.Empty, "RabbitMQ", nodes, edges, DateTimeOffset.UtcNow);

    /// <summary>Producer → topic Exchange (binding <c>order.*</c>) → Queue → Consumer.</summary>
    private static Scenario Pipeline(
        Dictionary<string, object?>? producer = null, Dictionary<string, object?>? consumer = null)
        => ScenarioOf(
            [
                NodeOf("producer", NodeType.Producer, producer ?? new() { ["routingKey"] = "order.created" }),
                NodeOf("exchange", NodeType.Exchange, new() { ["exchangeType"] = "topic" }),
                NodeOf("orders", NodeType.Queue),
                NodeOf("consumer", NodeType.Consumer, consumer),
            ],
            [
                new Edge("publish", "producer", "exchange"),
                new Edge("bind", "exchange", "orders", config: new Dictionary<string, object?> { ["bindingKey"] = "order.*" }),
                new Edge("deliver", "orders", "consumer"),
            ]);

    private static List<SimulationEvent> ChainOf(IReadOnlyList<SimulationEvent> timeline, Guid messageId)
        => timeline.Where(e => e.CorrelationId == messageId && e.Type != EventTypes.ConsumerRegistered).ToList();

    private static Guid FirstPublished(IReadOnlyList<SimulationEvent> timeline)
        => timeline.First(e => e.Type == EventTypes.MessagePublished).CorrelationId;

    [Fact]
    public async Task Happy_path_emits_the_full_canonical_chain_with_correct_sources_targets_and_payloads()
    {
        var (simulation, timeline) = await new EngineHarness().RunAsync(Pipeline(), maxTicks: 3, tickIntervalMs: 200);

        simulation.Status.Should().Be(SimulationStatus.Completed);
        var chain = ChainOf(timeline, FirstPublished(timeline));

        chain.Select(e => (e.Tick, e.Type, e.SourceNodeId, e.TargetNodeId)).Should().Equal(
            (1, EventTypes.MessagePublished, "producer", "exchange"),
            (1, EventTypes.MessageRouted, "exchange", "orders"),
            (1, EventTypes.MessageEnqueued, "orders", null),
            (2, EventTypes.MessageDequeued, "orders", "consumer"),
            (2, EventTypes.MessageReceived, "orders", "consumer"),
            (3, EventTypes.MessageProcessed, "consumer", null),
            (3, EventTypes.AckReceived, "consumer", "orders"));

        chain[0].Payload["routingKey"].Should().Be("order.created");
        chain[0].Payload["sizeBytes"].Should().Be(512);
        chain[1].Payload["binding"].Should().Be("order.*");
        chain[2].Payload["queueDepth"].Should().Be(1);
        chain[3].Payload["queueDepth"].Should().Be(0);
        chain[4].Payload["deliveryTag"].Should().Be(1UL);
        chain[5].Payload["latencyMs"].Should().Be(200, "one processing tick at 200 ms per tick");
        chain[6].Payload["deliveryTag"].Should().Be(1UL);
    }

    [Fact]
    public async Task Timeline_stays_gap_free_and_every_messaging_event_belongs_to_its_tick()
    {
        const int maxTicks = 6;
        var (_, timeline) = await new EngineHarness().RunAsync(Pipeline(), maxTicks);

        timeline.Select(e => e.Sequence).Should().Equal(Enumerable.Range(0, timeline.Count).Select(i => (long)i));
        timeline[0].Type.Should().Be(EventTypes.SimulationStarted);
        timeline[1].Should().Match<SimulationEvent>(e =>
            e.Type == EventTypes.ConsumerRegistered && e.Tick == 0
            && e.SourceNodeId == "consumer" && e.TargetNodeId == "orders");
        timeline[^1].Type.Should().Be(EventTypes.SimulationCompleted);

        // Events are grouped by tick and each tick's group opens with TickAdvanced.
        timeline.Select(e => e.Tick).Should().BeInAscendingOrder();
        foreach (var group in timeline.Where(e => e.Tick > 0).GroupBy(e => e.Tick))
        {
            group.First().Type.Should().Be(EventTypes.TickAdvanced);
        }
    }

    [Fact]
    public async Task Topic_routing_enqueues_only_on_queues_whose_binding_matches()
    {
        // Given a topic exchange with binding order.* to "orders" and payment.* to "payments",
        // when a producer publishes order.created, then only "orders" receives it.
        var scenario = ScenarioOf(
            [
                NodeOf("producer", NodeType.Producer, new() { ["routingKey"] = "order.created" }),
                NodeOf("exchange", NodeType.Exchange),
                NodeOf("orders", NodeType.Queue),
                NodeOf("payments", NodeType.Queue),
            ],
            [
                new Edge("publish", "producer", "exchange"),
                new Edge("b1", "exchange", "orders", label: "order.*"),
                new Edge("b2", "exchange", "payments", label: "payment.*"),
            ]);

        var (_, timeline) = await new EngineHarness().RunAsync(scenario, maxTicks: 3);

        timeline.Where(e => e.Type == EventTypes.MessageRouted).Should().HaveCount(3)
            .And.OnlyContain(e => e.TargetNodeId == "orders");
        timeline.Where(e => e.Type == EventTypes.MessageEnqueued).Should().HaveCount(3)
            .And.OnlyContain(e => e.SourceNodeId == "orders");
    }

    [Fact]
    public async Task Unroutable_message_is_dropped_and_never_enqueued()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("producer", NodeType.Producer, new() { ["routingKey"] = "invoice.paid" }),
                NodeOf("exchange", NodeType.Exchange, new() { ["exchangeType"] = "direct" }),
                NodeOf("orders", NodeType.Queue),
            ],
            [new Edge("publish", "producer", "exchange"), new Edge("bind", "exchange", "orders", label: "order.created")]);

        var (_, timeline) = await new EngineHarness().RunAsync(scenario, maxTicks: 1);

        var chain = ChainOf(timeline, FirstPublished(timeline));
        chain.Select(e => (e.Type, e.SourceNodeId)).Should().Equal(
            (EventTypes.MessagePublished, "producer"),
            (EventTypes.MessageDropped, "exchange"));
        chain[1].Payload["reason"].Should().Be("unroutable");
        timeline.Should().NotContain(e => e.Type == EventTypes.MessageEnqueued);
    }

    [Fact]
    public async Task Fanout_routes_one_copy_per_queue_interleaving_route_and_enqueue()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("producer", NodeType.Producer),
                NodeOf("exchange", NodeType.Exchange, new() { ["exchangeType"] = "fanout" }),
                NodeOf("orders", NodeType.Queue),
                NodeOf("audit", NodeType.Queue),
            ],
            [
                new Edge("publish", "producer", "exchange"),
                new Edge("b1", "exchange", "orders"),
                new Edge("b2", "exchange", "audit"),
            ]);

        var (_, timeline) = await new EngineHarness().RunAsync(scenario, maxTicks: 1);

        ChainOf(timeline, FirstPublished(timeline)).Select(e => (e.Type, e.SourceNodeId, e.TargetNodeId)).Should().Equal(
            (EventTypes.MessagePublished, "producer", "exchange"),
            (EventTypes.MessageRouted, "exchange", "orders"),
            (EventTypes.MessageEnqueued, "orders", null),
            (EventTypes.MessageRouted, "exchange", "audit"),
            (EventTypes.MessageEnqueued, "audit", null));
    }

    [Fact]
    public async Task Producer_to_queue_publishes_via_the_default_exchange_without_a_routing_hop()
    {
        var scenario = ScenarioOf(
            [NodeOf("producer", NodeType.Producer), NodeOf("orders", NodeType.Queue)],
            [new Edge("publish", "producer", "orders")]);

        var (_, timeline) = await new EngineHarness().RunAsync(scenario, maxTicks: 1);

        ChainOf(timeline, FirstPublished(timeline)).Select(e => (e.Type, e.SourceNodeId, e.TargetNodeId)).Should().Equal(
            (EventTypes.MessagePublished, "producer", "orders"),
            (EventTypes.MessageEnqueued, "orders", null));
    }

    [Fact]
    public async Task Competing_consumers_share_a_queue_round_robin()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("producer", NodeType.Producer, new() { ["publishRatePerTick"] = 4 }),
                NodeOf("orders", NodeType.Queue),
                NodeOf("c1", NodeType.Consumer),
                NodeOf("c2", NodeType.Consumer),
            ],
            [new Edge("publish", "producer", "orders"), new Edge("d1", "orders", "c1"), new Edge("d2", "orders", "c2")]);

        var (_, timeline) = await new EngineHarness().RunAsync(scenario, maxTicks: 2);

        timeline.Where(e => e.Type == EventTypes.MessageReceived).Select(e => e.TargetNodeId)
            .Should().Equal("c1", "c2", "c1", "c2");
    }

    [Fact]
    public async Task Prefetch_bounds_unacked_deliveries_so_the_queue_backs_up_behind_a_slow_consumer()
    {
        var (_, timeline) = await new EngineHarness().RunAsync(
            Pipeline(consumer: new() { ["prefetch"] = 1, ["processingTicks"] = 3 }), maxTicks: 10);

        // With prefetch 1, a new delivery only happens once the previous one is acked.
        var unacked = 0;
        foreach (var e in timeline)
        {
            if (e.Type == EventTypes.MessageReceived)
            {
                unacked++;
            }
            else if (e.Type == EventTypes.AckReceived)
            {
                unacked--;
            }

            unacked.Should().BeInRange(0, 1);
        }

        // One publish per tick vs one completion every 3 ticks: depth keeps growing.
        timeline.Last(e => e.Type == EventTypes.MessageEnqueued).Payload["queueDepth"]
            .Should().BeOfType<int>().Which.Should().BeGreaterThan(3);
    }

    [Fact]
    public async Task Auto_ack_consumer_processes_without_any_ack_being_observed()
    {
        var (_, timeline) = await new EngineHarness().RunAsync(
            Pipeline(consumer: new() { ["ackMode"] = "auto" }), maxTicks: 5);

        timeline.Should().Contain(e => e.Type == EventTypes.MessageProcessed);
        timeline.Should().NotContain(e => e.Type == EventTypes.AckReceived);
    }

    [Fact]
    public async Task Same_scenario_produces_identical_event_streams_across_runs()
    {
        var scenario = Pipeline(producer: new() { ["routingKey"] = "order.created", ["publishRatePerTick"] = 3 });

        var (_, first) = await new EngineHarness().RunAsync(scenario, maxTicks: 12);
        var (_, second) = await new EngineHarness().RunAsync(scenario, maxTicks: 12);

        static List<(long, int, string, string, string?)> Project(IReadOnlyList<SimulationEvent> events)
            => events.Select(e => (e.Sequence, e.Tick, e.Type, e.SourceNodeId, e.TargetNodeId)).ToList();
        Project(second).Should().Equal(Project(first));
    }

    [Fact]
    public async Task Broker_resources_are_deleted_when_the_run_ends()
    {
        var harness = new EngineHarness();

        var (simulation, _) = await harness.RunAsync(Pipeline(), maxTicks: 2);

        // Re-declaring would throw if the run had leaked its topology (ADR-003).
        var redeclare = () => harness.Broker.DeclareTopologyAsync(
            simulation.Id, new BrokerTopology([], [], []), CancellationToken.None);
        await redeclare.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Invalid_messaging_config_fails_the_simulation_without_emitting_messages()
    {
        var (simulation, timeline) = await new EngineHarness().RunAsync(
            Pipeline(consumer: new() { ["ackMode"] = "sometimes" }), maxTicks: 3);

        simulation.Status.Should().Be(SimulationStatus.Failed);
        timeline.Should().ContainSingle().Which.Type.Should().Be(EventTypes.SimulationStarted);
    }
}