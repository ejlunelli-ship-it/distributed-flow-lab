using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Domain.Entities;
using DistributedFlowLab.Domain.Enums;
using DistributedFlowLab.Domain.Events;

namespace DistributedFlowLab.Infrastructure.Engine.Messaging;

/// <summary>
/// Drives a scenario's RabbitMQ topology through the <see cref="IMessageBroker"/>
/// port and translates every observed outcome into canonical messaging events
/// (event-model.md §3.3, rabbitmq.md — Flow). Each tick runs three phases, in order:
/// <list type="number">
/// <item><b>Complete</b> — deliveries whose processing time elapsed emit
///   <c>MessageProcessed</c>, then (manual ack) the broker ack and <c>AckReceived</c>.</item>
/// <item><b>Deliver</b> — each queue hands messages to its consumers round-robin
///   (competing consumers), bounded by prefetch: <c>MessageDequeued</c>, <c>MessageReceived</c>.</item>
/// <item><b>Publish</b> — producers publish: <c>MessagePublished</c>, then each routing hop's
///   <c>MessageRouted</c> followed by <c>MessageEnqueued</c>, or <c>MessageDropped</c> if unroutable.</item>
/// </list>
/// Completing before delivering and delivering before publishing means each hop of a
/// message lands on a later tick, so the client can animate every stage distinctly.
/// All message events carry the message id as <c>correlationId</c>.
/// </summary>
public sealed class MessageFlowBehavior : ISimulationBehavior
{
    private const string UnroutableReason = "unroutable";

    private readonly Simulation _simulation;
    private readonly MessagingTopology _topology;
    private readonly IMessageBroker _broker;
    private readonly IEventEmitter _events;

    /// <summary>Subscriptions grouped per queue, in topology order, with a round-robin cursor each.</summary>
    private readonly List<QueueConsumers> _queueConsumers;
    private readonly Dictionary<Subscription, int> _unacked = new();
    private readonly List<InFlightDelivery> _inFlight = new();
    private bool _declared;

    public MessageFlowBehavior(Simulation simulation, MessagingTopology topology, IMessageBroker broker, IEventEmitter events)
    {
        _simulation = simulation;
        _topology = topology;
        _broker = broker;
        _events = events;
        _queueConsumers = topology.Subscriptions
            .GroupBy(s => s.QueueId, StringComparer.Ordinal)
            .Select(g => new QueueConsumers(g.Key, g.ToList()))
            .ToList();
    }

    /// <summary>
    /// Lifecycle commands mutate the aggregate concurrently with the tick loop; once
    /// the run has left Running, no further messaging events may be emitted.
    /// </summary>
    private bool IsRunning => _simulation.Status == SimulationStatus.Running;

    public async Task StartAsync(int tick, CancellationToken cancellationToken)
    {
        await _broker.DeclareTopologyAsync(_simulation.Id, _topology.Broker, cancellationToken);
        _declared = true;

        foreach (var subscription in _topology.Subscriptions)
        {
            await EmitAsync(
                tick, EventTypes.ConsumerRegistered, subscription.ConsumerId, subscription.QueueId, correlationId: null,
                new Dictionary<string, object?> { ["subscription"] = subscription.QueueId }, cancellationToken);
        }
    }

    public async Task OnTickAsync(int tick, CancellationToken cancellationToken)
    {
        await CompleteProcessingAsync(tick, cancellationToken);
        await DeliverAsync(tick, cancellationToken);
        await PublishAsync(tick, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_declared)
        {
            await _broker.DeleteTopologyAsync(_simulation.Id, cancellationToken);
            _declared = false;
        }
    }

    private async Task CompleteProcessingAsync(int tick, CancellationToken cancellationToken)
    {
        // Snapshot in delivery order so completions are emitted deterministically.
        foreach (var delivery in _inFlight.Where(d => d.DueTick <= tick).ToList())
        {
            if (!IsRunning)
            {
                return;
            }

            _inFlight.Remove(delivery);
            var subscription = delivery.Subscription;
            var latencyMs = (tick - delivery.ReceivedTick) * _simulation.Options.TickIntervalMs;

            await EmitAsync(
                tick, EventTypes.MessageProcessed, subscription.ConsumerId, target: null, delivery.MessageId,
                new Dictionary<string, object?> { ["latencyMs"] = latencyMs }, cancellationToken);

            if (subscription.AutoAck)
            {
                // Auto-ack: the broker forgot the message at delivery — there is no ack to observe.
                continue;
            }

            await _broker.AckAsync(_simulation.Id, subscription.ConsumerId, delivery.DeliveryTag, cancellationToken);
            _unacked[subscription]--;

            await EmitAsync(
                tick, EventTypes.AckReceived, subscription.ConsumerId, subscription.QueueId, delivery.MessageId,
                new Dictionary<string, object?> { ["deliveryTag"] = delivery.DeliveryTag }, cancellationToken);
        }
    }

    private async Task DeliverAsync(int tick, CancellationToken cancellationToken)
    {
        foreach (var queue in _queueConsumers)
        {
            while (IsRunning && TryPickConsumer(queue, out var subscription))
            {
                var delivery = await _broker.GetAsync(
                    _simulation.Id, queue.QueueId, subscription.ConsumerId, subscription.AutoAck, cancellationToken);
                if (delivery is null)
                {
                    break; // Queue drained.
                }

                queue.AdvanceCursorPast(subscription);
                if (!subscription.AutoAck)
                {
                    _unacked[subscription] = _unacked.GetValueOrDefault(subscription) + 1;
                }

                _inFlight.Add(new InFlightDelivery(
                    subscription, delivery.MessageId, delivery.DeliveryTag, tick, tick + subscription.ProcessingTicks));

                await EmitAsync(
                    tick, EventTypes.MessageDequeued, queue.QueueId, subscription.ConsumerId, delivery.MessageId,
                    new Dictionary<string, object?> { ["queueDepth"] = delivery.QueueDepth }, cancellationToken);
                await EmitAsync(
                    tick, EventTypes.MessageReceived, queue.QueueId, subscription.ConsumerId, delivery.MessageId,
                    new Dictionary<string, object?> { ["deliveryTag"] = delivery.DeliveryTag }, cancellationToken);
            }
        }
    }

    /// <summary>Next consumer in round-robin order that still has prefetch credit.</summary>
    private bool TryPickConsumer(QueueConsumers queue, out Subscription subscription)
    {
        for (var offset = 0; offset < queue.Subscriptions.Count; offset++)
        {
            var candidate = queue.Subscriptions[(queue.Cursor + offset) % queue.Subscriptions.Count];
            if (candidate.AutoAck || candidate.Prefetch == 0 || _unacked.GetValueOrDefault(candidate) < candidate.Prefetch)
            {
                subscription = candidate;
                return true;
            }
        }

        subscription = null!;
        return false;
    }

    private async Task PublishAsync(int tick, CancellationToken cancellationToken)
    {
        foreach (var producer in _topology.Producers)
        {
            foreach (var route in producer.Routes)
            {
                for (var i = 0; i < producer.PublishRatePerTick; i++)
                {
                    if (!IsRunning)
                    {
                        return;
                    }

                    await PublishOneAsync(tick, producer, route, cancellationToken);
                }
            }
        }
    }

    private async Task PublishOneAsync(int tick, ProducerPlan producer, PublishRoute route, CancellationToken cancellationToken)
    {
        var message = new BrokerMessage(Guid.NewGuid(), route.RoutingKey, producer.Headers, producer.MessageSizeBytes);

        await EmitAsync(
            tick, EventTypes.MessagePublished, producer.ProducerId, route.TargetNodeId, message.MessageId,
            new Dictionary<string, object?>
            {
                ["routingKey"] = message.RoutingKey,
                ["sizeBytes"] = message.SizeBytes,
            },
            cancellationToken);

        var result = await _broker.PublishAsync(_simulation.Id, route.ExchangeId, message, cancellationToken);
        if (!result.IsRouted)
        {
            await EmitAsync(
                tick, EventTypes.MessageDropped, route.TargetNodeId, target: null, message.MessageId,
                new Dictionary<string, object?> { ["reason"] = UnroutableReason }, cancellationToken);
            return;
        }

        // Interleave each routing hop with the enqueue it caused, in routing order.
        var enqueued = result.Enqueued.ToDictionary(e => e.QueueId, StringComparer.Ordinal);
        foreach (var hop in result.Hops)
        {
            await EmitAsync(
                tick, EventTypes.MessageRouted, hop.SourceExchangeId, hop.DestinationId, message.MessageId,
                new Dictionary<string, object?>
                {
                    ["routingKey"] = message.RoutingKey,
                    ["binding"] = hop.BindingKey,
                },
                cancellationToken);

            if (enqueued.Remove(hop.DestinationId, out var copy))
            {
                await EmitEnqueuedAsync(tick, copy, message.MessageId, cancellationToken);
            }
        }

        // Copies with no hop came through the default exchange (not a canvas node).
        foreach (var copy in result.Enqueued.Where(e => enqueued.ContainsKey(e.QueueId)))
        {
            await EmitEnqueuedAsync(tick, copy, message.MessageId, cancellationToken);
        }
    }

    private Task EmitEnqueuedAsync(int tick, EnqueuedCopy copy, Guid messageId, CancellationToken cancellationToken)
        => EmitAsync(
            tick, EventTypes.MessageEnqueued, copy.QueueId, target: null, messageId,
            new Dictionary<string, object?> { ["queueDepth"] = copy.QueueDepth }, cancellationToken);

    private async Task EmitAsync(
        int tick, string type, string source, string? target, Guid? correlationId,
        Dictionary<string, object?> payload, CancellationToken cancellationToken)
        => await _events.EmitAsync(_simulation.Id, tick, type, source, target, correlationId, payload, cancellationToken);

    private sealed record InFlightDelivery(
        Subscription Subscription, Guid MessageId, ulong DeliveryTag, int ReceivedTick, int DueTick);

    /// <summary>A queue's competing consumers and its round-robin cursor.</summary>
    private sealed class QueueConsumers(string queueId, List<Subscription> subscriptions)
    {
        public string QueueId { get; } = queueId;

        public List<Subscription> Subscriptions { get; } = subscriptions;

        public int Cursor { get; private set; }

        public void AdvanceCursorPast(Subscription subscription)
            => Cursor = (Subscriptions.IndexOf(subscription) + 1) % Subscriptions.Count;
    }
}