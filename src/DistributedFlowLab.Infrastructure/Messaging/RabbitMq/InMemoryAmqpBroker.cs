using System.Collections.Concurrent;

using DistributedFlowLab.Application.Abstractions;

namespace DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

/// <summary>
/// A deterministic, in-process model of a RabbitMQ broker behind
/// <see cref="IMessageBroker"/> (ADR-003 "in-memory deterministic mode", ADR-017).
/// It reproduces the AMQP rules the MVP curriculum depends on: exchange-type
/// routing (<see cref="AmqpRouting"/>), exchange-to-exchange bindings, the default
/// exchange, at-most-one copy per queue, FIFO queues, per-channel delivery tags,
/// and the unacked set. Routing is breadth-first in binding declaration order, so
/// identical inputs always produce identical outcomes.
/// <para>
/// State is isolated per simulation. A simulation's calls come sequentially from
/// its own tick loop (see the port contract), so per-simulation state needs no locking.
/// </para>
/// </summary>
public sealed class InMemoryAmqpBroker : IMessageBroker
{
    private readonly ConcurrentDictionary<Guid, VirtualHost> _hosts = new();

    public Task DeclareTopologyAsync(Guid simulationId, BrokerTopology topology, CancellationToken cancellationToken)
    {
        if (!_hosts.TryAdd(simulationId, new VirtualHost(topology)))
        {
            throw new InvalidOperationException($"Topology for simulation {simulationId} is already declared.");
        }

        return Task.CompletedTask;
    }

    public Task<PublishResult> PublishAsync(Guid simulationId, string exchangeId, BrokerMessage message, CancellationToken cancellationToken)
        => Task.FromResult(HostFor(simulationId).Publish(exchangeId, message));

    public Task<BrokerDelivery?> GetAsync(Guid simulationId, string queueId, string consumerId, bool autoAck, CancellationToken cancellationToken)
        => Task.FromResult(HostFor(simulationId).Get(queueId, consumerId, autoAck));

    public Task AckAsync(Guid simulationId, string consumerId, ulong deliveryTag, CancellationToken cancellationToken)
    {
        HostFor(simulationId).Ack(consumerId, deliveryTag);
        return Task.CompletedTask;
    }

    public Task DeleteTopologyAsync(Guid simulationId, CancellationToken cancellationToken)
    {
        _hosts.TryRemove(simulationId, out _);
        return Task.CompletedTask;
    }

    private VirtualHost HostFor(Guid simulationId)
        => _hosts.TryGetValue(simulationId, out var host)
            ? host
            : throw new InvalidOperationException($"No topology is declared for simulation {simulationId}.");

    /// <summary>One simulation's isolated broker state (akin to a RabbitMQ vhost).</summary>
    private sealed class VirtualHost
    {
        private readonly Dictionary<string, ExchangeType> _exchanges;
        private readonly Dictionary<string, Queue<Guid>> _queues;
        private readonly ILookup<string, BindingDeclaration> _bindingsBySource;
        private readonly Dictionary<string, Channel> _channels = new(StringComparer.Ordinal);

        public VirtualHost(BrokerTopology topology)
        {
            _exchanges = topology.Exchanges.ToDictionary(e => e.Id, e => e.Type, StringComparer.Ordinal);
            _queues = topology.Queues.ToDictionary(q => q.Id, _ => new Queue<Guid>(), StringComparer.Ordinal);

            foreach (var binding in topology.Bindings)
            {
                if (!_exchanges.ContainsKey(binding.SourceExchangeId))
                {
                    throw new InvalidOperationException($"Binding source '{binding.SourceExchangeId}' is not a declared exchange.");
                }

                if (!_exchanges.ContainsKey(binding.DestinationId) && !_queues.ContainsKey(binding.DestinationId))
                {
                    throw new InvalidOperationException($"Binding destination '{binding.DestinationId}' is not a declared exchange or queue.");
                }
            }

            _bindingsBySource = topology.Bindings.ToLookup(b => b.SourceExchangeId, StringComparer.Ordinal);
        }

        public PublishResult Publish(string exchangeId, BrokerMessage message)
        {
            if (exchangeId == BrokerTopology.DefaultExchangeId)
            {
                // Default exchange: every queue is bound by its own name. It is not a
                // scenario node, so it contributes no visible routing hop.
                return _queues.ContainsKey(message.RoutingKey)
                    ? new PublishResult([], [Enqueue(message.RoutingKey, message.MessageId)])
                    : new PublishResult([], []);
            }

            if (!_exchanges.ContainsKey(exchangeId))
            {
                throw new InvalidOperationException($"Exchange '{exchangeId}' is not declared.");
            }

            var hops = new List<RouteHop>();
            var enqueued = new List<EnqueuedCopy>();
            var visitedExchanges = new HashSet<string>(StringComparer.Ordinal) { exchangeId };
            var reachedQueues = new HashSet<string>(StringComparer.Ordinal);
            var frontier = new Queue<string>();
            frontier.Enqueue(exchangeId);

            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                var type = _exchanges[current];

                foreach (var binding in _bindingsBySource[current])
                {
                    if (!AmqpRouting.Matches(type, binding, message))
                    {
                        continue;
                    }

                    if (_queues.ContainsKey(binding.DestinationId))
                    {
                        // A queue receives at most one copy, however many paths match.
                        if (reachedQueues.Add(binding.DestinationId))
                        {
                            hops.Add(new RouteHop(current, binding.DestinationId, binding.BindingKey));
                            enqueued.Add(Enqueue(binding.DestinationId, message.MessageId));
                        }
                    }
                    else if (visitedExchanges.Add(binding.DestinationId))
                    {
                        // Exchange-to-exchange binding; the visited set also breaks cycles.
                        hops.Add(new RouteHop(current, binding.DestinationId, binding.BindingKey));
                        frontier.Enqueue(binding.DestinationId);
                    }
                }
            }

            return new PublishResult(hops, enqueued);
        }

        public BrokerDelivery? Get(string queueId, string consumerId, bool autoAck)
        {
            var queue = QueueFor(queueId);
            if (!queue.TryDequeue(out var messageId))
            {
                return null;
            }

            if (!_channels.TryGetValue(consumerId, out var channel))
            {
                channel = new Channel();
                _channels[consumerId] = channel;
            }

            var deliveryTag = ++channel.LastDeliveryTag;
            if (!autoAck)
            {
                channel.Unacked[deliveryTag] = messageId;
            }

            return new BrokerDelivery(messageId, deliveryTag, queue.Count);
        }

        public void Ack(string consumerId, ulong deliveryTag)
        {
            if (!_channels.TryGetValue(consumerId, out var channel) || !channel.Unacked.Remove(deliveryTag))
            {
                // RabbitMQ closes the channel with PRECONDITION_FAILED on an unknown tag.
                throw new InvalidOperationException(
                    $"Consumer '{consumerId}' has no unacked delivery with tag {deliveryTag}.");
            }
        }

        private EnqueuedCopy Enqueue(string queueId, Guid messageId)
        {
            var queue = QueueFor(queueId);
            queue.Enqueue(messageId);
            return new EnqueuedCopy(queueId, queue.Count);
        }

        private Queue<Guid> QueueFor(string queueId)
            => _queues.TryGetValue(queueId, out var queue)
                ? queue
                : throw new InvalidOperationException($"Queue '{queueId}' is not declared.");
    }

    /// <summary>A consumer's channel: its delivery-tag counter and unacked deliveries.</summary>
    private sealed class Channel
    {
        public ulong LastDeliveryTag { get; set; }

        public Dictionary<ulong, Guid> Unacked { get; } = new();
    }
}