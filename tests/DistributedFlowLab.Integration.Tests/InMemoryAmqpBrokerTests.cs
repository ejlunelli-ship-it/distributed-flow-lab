using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// Broker-level AMQP behavior of the in-memory adapter: routing outcomes,
/// exchange-to-exchange bindings, the default exchange, FIFO delivery,
/// per-channel delivery tags, the ack contract, and per-simulation isolation.
/// </summary>
public sealed class InMemoryAmqpBrokerTests
{
    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly InMemoryAmqpBroker _broker = new();
    private readonly Guid _simulationId = Guid.NewGuid();

    private static BindingDeclaration Bind(string source, string destination, string key = "")
        => new(source, destination, key, None);

    private static BrokerMessage Message(string routingKey) => new(Guid.NewGuid(), routingKey, None, 128);

    private Task DeclareAsync(
        IReadOnlyList<ExchangeDeclaration> exchanges,
        IReadOnlyList<string> queues,
        IReadOnlyList<BindingDeclaration> bindings)
        => _broker.DeclareTopologyAsync(
            _simulationId,
            new BrokerTopology(exchanges, queues.Select(q => new QueueDeclaration(q)).ToList(), bindings),
            Ct);

    [Fact]
    public async Task Topic_exchange_routes_only_to_queues_whose_binding_matches()
    {
        await DeclareAsync(
            [new ExchangeDeclaration("x", ExchangeType.Topic)],
            ["orders", "payments"],
            [Bind("x", "orders", "order.*"), Bind("x", "payments", "payment.*")]);

        var result = await _broker.PublishAsync(_simulationId, "x", Message("order.created"), Ct);

        result.Hops.Should().Equal(new RouteHop("x", "orders", "order.*"));
        result.Enqueued.Should().Equal(new EnqueuedCopy("orders", 1));
    }

    [Fact]
    public async Task Fanout_copies_the_message_to_every_bound_queue()
    {
        await DeclareAsync(
            [new ExchangeDeclaration("x", ExchangeType.Fanout)],
            ["a", "b"],
            [Bind("x", "a"), Bind("x", "b")]);

        var result = await _broker.PublishAsync(_simulationId, "x", Message("k"), Ct);

        result.Enqueued.Select(e => e.QueueId).Should().Equal("a", "b");
    }

    [Fact]
    public async Task Unmatched_routing_key_is_unroutable_and_enqueues_nothing()
    {
        await DeclareAsync(
            [new ExchangeDeclaration("x", ExchangeType.Direct)],
            ["orders"],
            [Bind("x", "orders", "order.created")]);

        var result = await _broker.PublishAsync(_simulationId, "x", Message("order.cancelled"), Ct);

        result.IsRouted.Should().BeFalse();
        (await _broker.GetAsync(_simulationId, "orders", "c", autoAck: true, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Exchange_to_exchange_bindings_forward_and_record_each_hop()
    {
        await DeclareAsync(
            [new ExchangeDeclaration("edge", ExchangeType.Fanout), new ExchangeDeclaration("inner", ExchangeType.Direct)],
            ["q"],
            [Bind("edge", "inner"), Bind("inner", "q", "k")]);

        var result = await _broker.PublishAsync(_simulationId, "edge", Message("k"), Ct);

        result.Hops.Should().Equal(new RouteHop("edge", "inner", string.Empty), new RouteHop("inner", "q", "k"));
        result.Enqueued.Should().Equal(new EnqueuedCopy("q", 1));
    }

    [Fact]
    public async Task A_queue_reached_by_several_paths_receives_one_copy_and_cycles_terminate()
    {
        await DeclareAsync(
            [new ExchangeDeclaration("a", ExchangeType.Fanout), new ExchangeDeclaration("b", ExchangeType.Fanout)],
            ["q"],
            [Bind("a", "q"), Bind("a", "b"), Bind("b", "a"), Bind("b", "q")]);

        var result = await _broker.PublishAsync(_simulationId, "a", Message("k"), Ct);

        result.Enqueued.Should().Equal(new EnqueuedCopy("q", 1));
    }

    [Fact]
    public async Task Default_exchange_delivers_to_the_queue_named_by_the_routing_key_without_hops()
    {
        await DeclareAsync([], ["orders"], []);

        var routed = await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("orders"), Ct);
        var unknown = await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("nope"), Ct);

        routed.Hops.Should().BeEmpty();
        routed.Enqueued.Should().Equal(new EnqueuedCopy("orders", 1));
        unknown.IsRouted.Should().BeFalse();
    }

    [Fact]
    public async Task Queues_are_fifo_and_delivery_tags_start_at_one_per_consumer_channel()
    {
        await DeclareAsync([], ["q"], []);
        var first = Message("q");
        var second = Message("q");
        var third = Message("q");
        foreach (var message in new[] { first, second, third })
        {
            await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, message, Ct);
        }

        var c1a = await _broker.GetAsync(_simulationId, "q", "c1", autoAck: false, Ct);
        var c2a = await _broker.GetAsync(_simulationId, "q", "c2", autoAck: false, Ct);
        var c1b = await _broker.GetAsync(_simulationId, "q", "c1", autoAck: false, Ct);

        c1a.Should().Be(new BrokerDelivery(first.MessageId, 1, 2));
        c2a.Should().Be(new BrokerDelivery(second.MessageId, 1, 1));
        c1b.Should().Be(new BrokerDelivery(third.MessageId, 2, 0));
    }

    [Fact]
    public async Task Ack_removes_an_unacked_delivery_and_rejects_unknown_or_repeated_tags()
    {
        await DeclareAsync([], ["q"], []);
        await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("q"), Ct);
        var delivery = (await _broker.GetAsync(_simulationId, "q", "c", autoAck: false, Ct))!;

        await _broker.AckAsync(_simulationId, "c", delivery.DeliveryTag, Ct);

        var ackAgain = () => _broker.AckAsync(_simulationId, "c", delivery.DeliveryTag, Ct);
        await ackAgain.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Auto_ack_deliveries_are_never_unacked()
    {
        await DeclareAsync([], ["q"], []);
        await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("q"), Ct);
        var delivery = (await _broker.GetAsync(_simulationId, "q", "c", autoAck: true, Ct))!;

        var ack = () => _broker.AckAsync(_simulationId, "c", delivery.DeliveryTag, Ct);
        await ack.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Simulations_are_isolated_and_deleting_a_topology_frees_its_id()
    {
        var other = Guid.NewGuid();
        await DeclareAsync([], ["q"], []);
        await _broker.DeclareTopologyAsync(other, new BrokerTopology([], [new QueueDeclaration("q")], []), Ct);

        await _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("q"), Ct);
        (await _broker.GetAsync(other, "q", "c", autoAck: true, Ct)).Should().BeNull();

        await _broker.DeleteTopologyAsync(_simulationId, Ct);
        var publishAfterDelete = () => _broker.PublishAsync(_simulationId, BrokerTopology.DefaultExchangeId, Message("q"), Ct);
        await publishAfterDelete.Should().ThrowAsync<InvalidOperationException>();
        await DeclareAsync([], ["q"], []); // re-declaring after delete is legal
    }

    [Fact]
    public async Task Declaring_a_binding_to_an_unknown_destination_is_rejected()
    {
        var declare = () => DeclareAsync([new ExchangeDeclaration("x", ExchangeType.Direct)], [], [Bind("x", "ghost")]);

        await declare.Should().ThrowAsync<InvalidOperationException>();
    }
}