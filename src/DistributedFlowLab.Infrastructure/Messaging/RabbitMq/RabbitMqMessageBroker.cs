using System.Collections.Concurrent;

using DistributedFlowLab.Application.Abstractions;

using Microsoft.Extensions.Options;

using RabbitMQ.Client;

namespace DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

/// <summary>
/// The real-broker adapter behind <see cref="IMessageBroker"/> (ADR-003, ADR-019).
/// Every simulation gets its own exchanges and queues, named
/// <c>dfl.{simulationId}.x.{nodeId}</c> / <c>dfl.{simulationId}.q.{nodeId}</c>.
/// <para>
/// <b>Observing routing.</b> AMQP never tells a publisher which queues received a
/// message, so each publish is bracketed by queue-depth observations: the message is
/// published with publisher confirms (the broker has routed it before the call
/// returns), and the queues whose depth grew by one are the copies the broker made.
/// This is exact because a simulation's queues are private to it and drained only
/// by its own sequential tick loop. The shared <see cref="AmqpTopologyRouter"/>
/// explains the hops, and the broker's observed outcome must match the model —
/// otherwise the publish fails rather than teaching a wrong mental model.
/// </para>
/// <para>
/// Each consumer gets its own channel, because AMQP delivery tags are per-channel.
/// </para>
/// </summary>
public sealed class RabbitMqMessageBroker : IMessageBroker, IAsyncDisposable
{
    private readonly RabbitMqConnectionProvider _connections;
    private readonly RabbitMqOptions _options;
    private readonly ConcurrentDictionary<Guid, SimulationResources> _simulations = new();

    public RabbitMqMessageBroker(RabbitMqConnectionProvider connections, IOptions<RabbitMqOptions> options)
    {
        _connections = connections;
        _options = options.Value;
    }

    public async Task DeclareTopologyAsync(Guid simulationId, BrokerTopology topology, CancellationToken cancellationToken)
    {
        // Validate before touching the broker, so an invalid topology leaves nothing behind.
        var router = new AmqpTopologyRouter(topology);
        if (_simulations.ContainsKey(simulationId))
        {
            throw new InvalidOperationException($"Topology for simulation {simulationId} is already declared.");
        }

        var connection = await _connections.GetConnectionAsync(cancellationToken);
        var control = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        var resources = new SimulationResources(simulationId, topology, router, connection, control);

        try
        {
            foreach (var exchange in topology.Exchanges)
            {
                await control.ExchangeDeclareAsync(
                    resources.ExchangeName(exchange.Id), exchange.Type.ToString().ToLowerInvariant(),
                    durable: false, autoDelete: false, cancellationToken: cancellationToken);
            }

            var queueArguments = new Dictionary<string, object?>
            {
                ["x-expires"] = (int)TimeSpan.FromMinutes(_options.QueueExpiryMinutes).TotalMilliseconds,
            };
            foreach (var queue in topology.Queues)
            {
                await control.QueueDeclareAsync(
                    resources.QueueName(queue.Id), durable: false, exclusive: false, autoDelete: false,
                    arguments: queueArguments, cancellationToken: cancellationToken);
            }

            foreach (var binding in topology.Bindings)
            {
                var arguments = binding.Arguments.ToDictionary(a => a.Key, a => (object?)a.Value);
                if (router.IsQueue(binding.DestinationId))
                {
                    await control.QueueBindAsync(
                        resources.QueueName(binding.DestinationId), resources.ExchangeName(binding.SourceExchangeId),
                        binding.BindingKey, arguments, cancellationToken: cancellationToken);
                }
                else
                {
                    await control.ExchangeBindAsync(
                        resources.ExchangeName(binding.DestinationId), resources.ExchangeName(binding.SourceExchangeId),
                        binding.BindingKey, arguments, cancellationToken: cancellationToken);
                }
            }
        }
        catch
        {
            await DeleteResourcesAsync(resources, CancellationToken.None);
            throw;
        }

        if (!_simulations.TryAdd(simulationId, resources))
        {
            await DeleteResourcesAsync(resources, CancellationToken.None);
            throw new InvalidOperationException($"Topology for simulation {simulationId} is already declared.");
        }
    }

    public async Task<PublishResult> PublishAsync(
        Guid simulationId, string exchangeId, BrokerMessage message, CancellationToken cancellationToken)
    {
        var resources = ResourcesFor(simulationId);
        var plan = resources.Router.Route(exchangeId, message);

        var before = await ObserveDepthsAsync(resources, cancellationToken);

        // The default exchange routes by queue name, so the routing key is translated
        // to the namespaced queue name (a non-queue key routes nowhere, as in the model).
        var (exchange, routingKey) = exchangeId == BrokerTopology.DefaultExchangeId
            ? (string.Empty, resources.QueueName(message.RoutingKey))
            : (resources.ExchangeName(exchangeId), message.RoutingKey);
        var properties = new BasicProperties
        {
            MessageId = message.MessageId.ToString(),
            DeliveryMode = DeliveryModes.Transient,
            Headers = message.Headers.ToDictionary(h => h.Key, h => (object?)h.Value),
        };

        // Confirm tracking: completes once the broker has routed the message.
        await resources.Control.BasicPublishAsync(
            exchange, routingKey, mandatory: false, properties, ReadOnlyMemory<byte>.Empty, cancellationToken);

        var after = await ObserveDepthsAsync(resources, cancellationToken);
        var observed = ObservedCopies(resources, message, before, after);

        if (!observed.SetEquals(plan.QueueIds))
        {
            throw new InvalidOperationException(
                $"RabbitMQ routed message {message.MessageId} to [{string.Join(", ", observed.Order(StringComparer.Ordinal))}] "
                + $"but the routing model predicted [{string.Join(", ", plan.QueueIds)}].");
        }

        return new PublishResult(
            plan.Hops,
            plan.QueueIds.Select(queueId => new EnqueuedCopy(queueId, after[queueId])).ToList());
    }

    public async Task<BrokerDelivery?> GetAsync(
        Guid simulationId, string queueId, string consumerId, bool autoAck, CancellationToken cancellationToken)
    {
        var resources = ResourcesFor(simulationId);
        if (!resources.Router.IsQueue(queueId))
        {
            throw new InvalidOperationException($"Queue '{queueId}' is not declared.");
        }

        var consumer = await resources.ConsumerAsync(consumerId, cancellationToken);
        var result = await consumer.Channel.BasicGetAsync(resources.QueueName(queueId), autoAck, cancellationToken);
        if (result is null)
        {
            return null;
        }

        if (!autoAck)
        {
            consumer.Unacked.Add(result.DeliveryTag);
        }

        return new BrokerDelivery(
            Guid.Parse(result.BasicProperties.MessageId ?? throw new InvalidOperationException("Delivery without a message id.")),
            result.DeliveryTag,
            checked((int)result.MessageCount));
    }

    public async Task AckAsync(Guid simulationId, string consumerId, ulong deliveryTag, CancellationToken cancellationToken)
    {
        var resources = ResourcesFor(simulationId);

        // Checked client-side: the broker would close the channel with
        // PRECONDITION_FAILED on an unknown tag, losing the consumer's other deliveries.
        if (!resources.TryGetConsumer(consumerId, out var consumer) || !consumer.Unacked.Remove(deliveryTag))
        {
            throw new InvalidOperationException(
                $"Consumer '{consumerId}' has no unacked delivery with tag {deliveryTag}.");
        }

        await consumer.Channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken);
    }

    public async Task DeleteTopologyAsync(Guid simulationId, CancellationToken cancellationToken)
    {
        if (_simulations.TryRemove(simulationId, out var resources))
        {
            await DeleteResourcesAsync(resources, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var simulationId in _simulations.Keys.ToList())
        {
            if (_simulations.TryRemove(simulationId, out var resources))
            {
                await resources.CloseChannelsAsync();
            }
        }
    }

    private SimulationResources ResourcesFor(Guid simulationId)
        => _simulations.TryGetValue(simulationId, out var resources)
            ? resources
            : throw new InvalidOperationException($"No topology is declared for simulation {simulationId}.");

    private static async Task<Dictionary<string, int>> ObserveDepthsAsync(
        SimulationResources resources, CancellationToken cancellationToken)
    {
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var queue in resources.Topology.Queues)
        {
            var ok = await resources.Control.QueueDeclarePassiveAsync(resources.QueueName(queue.Id), cancellationToken);
            depths[queue.Id] = checked((int)ok.MessageCount);
        }

        return depths;
    }

    private static HashSet<string> ObservedCopies(
        SimulationResources resources, BrokerMessage message,
        Dictionary<string, int> before, Dictionary<string, int> after)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queue in resources.Topology.Queues)
        {
            switch (after[queue.Id] - before[queue.Id])
            {
                case 0:
                    break;
                case 1:
                    observed.Add(queue.Id);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Queue '{queue.Id}' changed by {after[queue.Id] - before[queue.Id]} while publishing "
                        + $"message {message.MessageId}; simulation queues must only change through the engine.");
            }
        }

        return observed;
    }

    private static async Task DeleteResourcesAsync(SimulationResources resources, CancellationToken cancellationToken)
    {
        try
        {
            // A dedicated channel: the control channel may have been closed by a broker error.
            await using var channel = await resources.Connection.CreateChannelAsync(cancellationToken: cancellationToken);
            foreach (var queue in resources.Topology.Queues)
            {
                await channel.QueueDeleteAsync(
                    resources.QueueName(queue.Id), ifUnused: false, ifEmpty: false, cancellationToken: cancellationToken);
            }

            foreach (var exchange in resources.Topology.Exchanges)
            {
                await channel.ExchangeDeleteAsync(
                    resources.ExchangeName(exchange.Id), ifUnused: false, cancellationToken: cancellationToken);
            }
        }
        finally
        {
            await resources.CloseChannelsAsync();
        }
    }

    /// <summary>One simulation's broker-side resources: names, routing model, and channels.</summary>
    private sealed class SimulationResources(
        Guid simulationId, BrokerTopology topology, AmqpTopologyRouter router, IConnection connection, IChannel control)
    {
        private readonly string _prefix = $"dfl.{simulationId:N}";
        private readonly Dictionary<string, ConsumerChannel> _consumers = new(StringComparer.Ordinal);

        public BrokerTopology Topology { get; } = topology;

        public AmqpTopologyRouter Router { get; } = router;

        public IConnection Connection { get; } = connection;

        /// <summary>Declares, publishes (with confirms), and observes queue depths.</summary>
        public IChannel Control { get; } = control;

        public string ExchangeName(string exchangeId) => $"{_prefix}.x.{exchangeId}";

        public string QueueName(string queueId) => $"{_prefix}.q.{queueId}";

        public async Task<ConsumerChannel> ConsumerAsync(string consumerId, CancellationToken cancellationToken)
        {
            if (!_consumers.TryGetValue(consumerId, out var consumer))
            {
                consumer = new ConsumerChannel(await Connection.CreateChannelAsync(cancellationToken: cancellationToken));
                _consumers[consumerId] = consumer;
            }

            return consumer;
        }

        public bool TryGetConsumer(string consumerId, out ConsumerChannel consumer)
            => _consumers.TryGetValue(consumerId, out consumer!);

        public async Task CloseChannelsAsync()
        {
            foreach (var consumer in _consumers.Values)
            {
                await consumer.Channel.DisposeAsync();
            }

            _consumers.Clear();
            await Control.DisposeAsync();
        }
    }

    /// <summary>A consumer's own channel (delivery tags are per-channel) and its unacked tags.</summary>
    private sealed class ConsumerChannel(IChannel channel)
    {
        public IChannel Channel { get; } = channel;

        public HashSet<ulong> Unacked { get; } = new();
    }
}