using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Exceptions;

namespace DistributedFlowLab.Infrastructure.Engine.Messaging;

/// <summary>One publish channel of a producer: where it publishes and with which routing key.</summary>
public sealed record PublishRoute(string TargetNodeId, string ExchangeId, string RoutingKey);

/// <summary>A producer that publishes <see cref="PublishRatePerTick"/> messages per route per tick.</summary>
public sealed record ProducerPlan(
    string ProducerId,
    int PublishRatePerTick,
    int MessageSizeBytes,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<PublishRoute> Routes);

/// <summary>
/// A consumer subscribed to a queue. <see cref="Prefetch"/> bounds unacked deliveries
/// (0 = unlimited, as in AMQP); with <see cref="AutoAck"/> prefetch does not apply.
/// </summary>
public sealed record Subscription(string QueueId, string ConsumerId, int Prefetch, bool AutoAck, int ProcessingTicks);

/// <summary>
/// The RabbitMQ reading of a scenario (rabbitmq.md — Architecture / Simulation):
/// <list type="bullet">
/// <item><c>Exchange</c> nodes → exchanges (<c>exchangeType</c>, default <c>topic</c>).</item>
/// <item><c>Queue</c> / <c>DeadLetterQueue</c> nodes → queues.</item>
/// <item><c>Exchange → Queue|DeadLetterQueue|Exchange</c> edges → bindings. The binding key is
///   edge <c>config.bindingKey</c>, else the edge label (the editor's routing-key/binding field).</item>
/// <item><c>Producer → Exchange</c> edges → publishes with edge <c>config.routingKey</c>, else the
///   producer's <c>routingKey</c>.</item>
/// <item><c>Producer → Queue</c> edges → publishes via the default exchange straight to that queue.</item>
/// <item><c>Queue|DeadLetterQueue → Consumer</c> edges → subscriptions.</item>
/// </list>
/// Edges to/from other node types belong to other concerns (Kafka, HTTP) and are ignored here.
/// Queue dead-letter wiring (<c>Queue → DeadLetterQueue</c>) is not interpreted yet.
/// </summary>
public sealed record MessagingTopology(
    BrokerTopology Broker,
    IReadOnlyList<ProducerPlan> Producers,
    IReadOnlyList<Subscription> Subscriptions)
{
    public const int DefaultPublishRatePerTick = 1;
    public const int MaxPublishRatePerTick = 100;
    public const int DefaultMessageSizeBytes = 512;
    public const int MaxMessageSizeBytes = 1_048_576;
    public const int DefaultPrefetch = 10;
    public const int MaxPrefetch = 1000;
    public const int DefaultProcessingTicks = 1;
    public const int MaxProcessingTicks = 1000;

    /// <summary>True when nothing publishes and nothing consumes — no messaging behavior needed.</summary>
    public bool IsEmpty => Producers.Count == 0 && Subscriptions.Count == 0;

    public static MessagingTopology Build(Scenario scenario)
    {
        var nodes = scenario.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        NodeType TypeOf(string id) => nodes[id].Type;
        static bool IsQueue(NodeType type) => type is NodeType.Queue or NodeType.DeadLetterQueue;

        var exchanges = scenario.Nodes
            .Where(n => n.Type == NodeType.Exchange)
            .Select(n => new ExchangeDeclaration(n.Id, ReadExchangeType(n)))
            .ToList();

        var queues = scenario.Nodes
            .Where(n => IsQueue(n.Type))
            .Select(n => new QueueDeclaration(n.Id))
            .ToList();

        var bindings = scenario.Edges
            .Where(e => TypeOf(e.SourceNodeId) == NodeType.Exchange
                && (IsQueue(TypeOf(e.TargetNodeId)) || TypeOf(e.TargetNodeId) == NodeType.Exchange))
            .Select(e => new BindingDeclaration(
                e.SourceNodeId,
                e.TargetNodeId,
                ConfigValues.ReadString(e.Config, "bindingKey", e.Id) ?? e.Label,
                ConfigValues.ReadStringMap(e.Config, "arguments", e.Id)))
            .ToList();

        var producers = scenario.Nodes
            .Where(n => n.Type == NodeType.Producer)
            .Select(n => BuildProducer(n, scenario.Edges, TypeOf))
            .Where(p => p.PublishRatePerTick > 0 && p.Routes.Count > 0)
            .ToList();

        var subscriptions = scenario.Edges
            .Where(e => IsQueue(TypeOf(e.SourceNodeId)) && TypeOf(e.TargetNodeId) == NodeType.Consumer)
            .Select(e => BuildSubscription(e.SourceNodeId, nodes[e.TargetNodeId]))
            .ToList();

        return new MessagingTopology(new BrokerTopology(exchanges, queues, bindings), producers, subscriptions);
    }

    private static ExchangeType ReadExchangeType(Node exchange)
    {
        var raw = ConfigValues.ReadString(exchange.Config, "exchangeType", exchange.Id);
        if (raw is null)
        {
            return ExchangeType.Topic;
        }

        return Enum.TryParse<ExchangeType>(raw, ignoreCase: true, out var type) && Enum.IsDefined(type)
            ? type
            : throw new InvalidScenarioException(
                $"'{exchange.Id}': config 'exchangeType' must be one of direct, topic, fanout, headers.");
    }

    private static ProducerPlan BuildProducer(Node producer, IReadOnlyList<Edge> edges, Func<string, NodeType> typeOf)
    {
        var defaultRoutingKey = ConfigValues.ReadString(producer.Config, "routingKey", producer.Id) ?? string.Empty;

        var routes = edges
            .Where(e => e.SourceNodeId == producer.Id)
            .Select(e => typeOf(e.TargetNodeId) switch
            {
                NodeType.Exchange => new PublishRoute(
                    e.TargetNodeId,
                    e.TargetNodeId,
                    ConfigValues.ReadString(e.Config, "routingKey", e.Id) ?? defaultRoutingKey),
                NodeType.Queue => new PublishRoute(e.TargetNodeId, BrokerTopology.DefaultExchangeId, e.TargetNodeId),
                _ => null,
            })
            .OfType<PublishRoute>()
            .ToList();

        return new ProducerPlan(
            producer.Id,
            ConfigValues.ReadInt(producer.Config, "publishRatePerTick", DefaultPublishRatePerTick, 0, MaxPublishRatePerTick, producer.Id),
            ConfigValues.ReadInt(producer.Config, "messageSizeBytes", DefaultMessageSizeBytes, 0, MaxMessageSizeBytes, producer.Id),
            ConfigValues.ReadStringMap(producer.Config, "headers", producer.Id),
            routes);
    }

    private static Subscription BuildSubscription(string queueId, Node consumer)
    {
        var ackMode = ConfigValues.ReadString(consumer.Config, "ackMode", consumer.Id) ?? "manual";
        var autoAck = ackMode.ToLowerInvariant() switch
        {
            "auto" => true,
            "manual" => false,
            _ => throw new InvalidScenarioException($"'{consumer.Id}': config 'ackMode' must be 'auto' or 'manual'."),
        };

        return new Subscription(
            queueId,
            consumer.Id,
            ConfigValues.ReadInt(consumer.Config, "prefetch", DefaultPrefetch, 0, MaxPrefetch, consumer.Id),
            autoAck,
            ConfigValues.ReadInt(consumer.Config, "processingTicks", DefaultProcessingTicks, 1, MaxProcessingTicks, consumer.Id));
    }
}