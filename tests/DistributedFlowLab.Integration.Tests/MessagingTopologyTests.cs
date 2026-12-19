using System.Text.Json;

using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Exceptions;
using DistributedFlowLab.Domain.ValueObjects;
using DistributedFlowLab.Infrastructure.Engine.Messaging;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>How a scenario's nodes and edges are read as a RabbitMQ topology (rabbitmq.md — Architecture).</summary>
public sealed class MessagingTopologyTests
{
    /// <summary>Config exactly as the API deserializes it: every value is a <see cref="JsonElement"/>.</summary>
    private static Dictionary<string, object?> Json(string json)
        => JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!;

    private static Node NodeOf(string id, NodeType type, Dictionary<string, object?>? config = null)
        => new(id, type, id, new Position(0, 0), config);

    private static Scenario ScenarioOf(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges)
        => Scenario.Create("s", string.Empty, string.Empty, nodes, edges, DateTimeOffset.UtcNow);

    [Fact]
    public void Reads_json_config_into_a_full_publish_route_binding_and_subscription_plan()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("p", NodeType.Producer, Json("""{"publishRatePerTick":3,"routingKey":"order.created","messageSizeBytes":64}""")),
                NodeOf("x", NodeType.Exchange, Json("""{"exchangeType":"direct"}""")),
                NodeOf("q", NodeType.Queue),
                NodeOf("c", NodeType.Consumer, Json("""{"prefetch":2,"ackMode":"auto","processingTicks":4}""")),
            ],
            [
                new Edge("e1", "p", "x"),
                new Edge("e2", "x", "q", config: Json("""{"bindingKey":"order.created"}""")),
                new Edge("e3", "q", "c"),
            ]);

        var topology = MessagingTopology.Build(scenario);

        topology.Broker.Exchanges.Should().Equal(new ExchangeDeclaration("x", ExchangeType.Direct));
        topology.Broker.Queues.Should().Equal(new QueueDeclaration("q"));
        topology.Broker.Bindings.Should().ContainSingle().Which.BindingKey.Should().Be("order.created");

        var producer = topology.Producers.Should().ContainSingle().Subject;
        producer.PublishRatePerTick.Should().Be(3);
        producer.MessageSizeBytes.Should().Be(64);
        producer.Routes.Should().Equal(new PublishRoute("x", "x", "order.created"));

        topology.Subscriptions.Should().Equal(new Subscription("q", "c", Prefetch: 2, AutoAck: true, ProcessingTicks: 4));
    }

    [Fact]
    public void Binding_key_falls_back_to_the_edge_label_and_edge_routing_key_overrides_the_producer()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("p", NodeType.Producer, Json("""{"routingKey":"from.node"}""")),
                NodeOf("x", NodeType.Exchange),
                NodeOf("q", NodeType.Queue),
            ],
            [
                new Edge("e1", "p", "x", config: Json("""{"routingKey":"from.edge"}""")),
                new Edge("e2", "x", "q", label: "order.*"),
            ]);

        var topology = MessagingTopology.Build(scenario);

        topology.Broker.Exchanges.Single().Type.Should().Be(ExchangeType.Topic, "topic is the editor's default");
        topology.Broker.Bindings.Single().BindingKey.Should().Be("order.*");
        topology.Producers.Single().Routes.Single().RoutingKey.Should().Be("from.edge");
    }

    [Fact]
    public void Producer_to_queue_publishes_through_the_default_exchange_to_that_queue()
    {
        var scenario = ScenarioOf(
            [NodeOf("p", NodeType.Producer), NodeOf("q", NodeType.Queue)],
            [new Edge("e1", "p", "q")]);

        MessagingTopology.Build(scenario).Producers.Single().Routes
            .Should().Equal(new PublishRoute("q", BrokerTopology.DefaultExchangeId, "q"));
    }

    [Fact]
    public void Defaults_apply_when_config_is_absent()
    {
        var scenario = ScenarioOf(
            [NodeOf("p", NodeType.Producer), NodeOf("q", NodeType.Queue), NodeOf("c", NodeType.Consumer)],
            [new Edge("e1", "p", "q"), new Edge("e2", "q", "c")]);

        var topology = MessagingTopology.Build(scenario);

        topology.Producers.Single().PublishRatePerTick.Should().Be(MessagingTopology.DefaultPublishRatePerTick);
        topology.Producers.Single().MessageSizeBytes.Should().Be(MessagingTopology.DefaultMessageSizeBytes);
        topology.Subscriptions.Single().Should().Be(new Subscription(
            "q", "c", MessagingTopology.DefaultPrefetch, AutoAck: false, MessagingTopology.DefaultProcessingTicks));
    }

    [Fact]
    public void Non_messaging_topologies_and_idle_producers_produce_an_empty_plan()
    {
        var scenario = ScenarioOf(
            [
                NodeOf("client", NodeType.Client),
                NodeOf("svc", NodeType.Service),
                NodeOf("p", NodeType.Producer, Json("""{"publishRatePerTick":0}""")),
                NodeOf("q", NodeType.Queue),
            ],
            [new Edge("e1", "client", "svc"), new Edge("e2", "p", "q")]);

        MessagingTopology.Build(scenario).IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData(NodeType.Exchange, """{"exchangeType":"broadcast"}""", "exchangeType")]
    [InlineData(NodeType.Consumer, """{"ackMode":"sometimes"}""", "ackMode")]
    [InlineData(NodeType.Consumer, """{"prefetch":-1}""", "prefetch")]
    [InlineData(NodeType.Consumer, """{"processingTicks":0}""", "processingTicks")]
    [InlineData(NodeType.Producer, """{"publishRatePerTick":"lots"}""", "publishRatePerTick")]
    public void Invalid_config_is_rejected_naming_the_node_and_key(NodeType type, string config, string key)
    {
        var scenario = ScenarioOf(
            [NodeOf("bad", type, Json(config)), NodeOf("q", NodeType.Queue), NodeOf("p", NodeType.Producer)],
            type == NodeType.Consumer ? [new Edge("e1", "q", "bad")] : type == NodeType.Producer ? [new Edge("e1", "bad", "q")] : []);

        var build = () => MessagingTopology.Build(scenario);

        build.Should().Throw<InvalidScenarioException>().WithMessage($"*'bad'*'{key}'*");
    }
}