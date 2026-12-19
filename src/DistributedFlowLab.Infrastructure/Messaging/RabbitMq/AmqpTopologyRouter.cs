using DistributedFlowLab.Application.Abstractions;

namespace DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

/// <summary>The routing decision for one publish: hops in routing order and the queues reached.</summary>
public sealed record RoutingPlan(IReadOnlyList<RouteHop> Hops, IReadOnlyList<string> QueueIds);

/// <summary>
/// The AMQP routing model of one declared topology, shared by every
/// <see cref="IMessageBroker"/> adapter (ADR-017, ADR-019). It validates the
/// topology once and then answers "where does this message go, and along which
/// bindings?" — breadth-first in binding declaration order, at most one copy per
/// queue, exchange-to-exchange bindings followed with cycle termination, and the
/// default exchange resolving the routing key as a queue id.
/// <para>
/// The in-memory adapter enqueues exactly this plan; the RabbitMQ adapter uses it to
/// explain the hops and verifies it against the queues the real broker filled.
/// </para>
/// </summary>
public sealed class AmqpTopologyRouter
{
    private readonly Dictionary<string, ExchangeType> _exchanges;
    private readonly HashSet<string> _queues;
    private readonly ILookup<string, BindingDeclaration> _bindingsBySource;

    public AmqpTopologyRouter(BrokerTopology topology)
    {
        _exchanges = new Dictionary<string, ExchangeType>(StringComparer.Ordinal);
        foreach (var exchange in topology.Exchanges)
        {
            if (exchange.Id == BrokerTopology.DefaultExchangeId || !_exchanges.TryAdd(exchange.Id, exchange.Type))
            {
                throw new InvalidOperationException($"Exchange id '{exchange.Id}' is reserved or declared twice.");
            }
        }

        _queues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queue in topology.Queues)
        {
            if (!_queues.Add(queue.Id) || _exchanges.ContainsKey(queue.Id))
            {
                throw new InvalidOperationException($"Queue id '{queue.Id}' is declared twice or clashes with an exchange.");
            }
        }

        foreach (var binding in topology.Bindings)
        {
            if (!_exchanges.ContainsKey(binding.SourceExchangeId))
            {
                throw new InvalidOperationException($"Binding source '{binding.SourceExchangeId}' is not a declared exchange.");
            }

            if (!IsExchange(binding.DestinationId) && !IsQueue(binding.DestinationId))
            {
                throw new InvalidOperationException($"Binding destination '{binding.DestinationId}' is not a declared exchange or queue.");
            }
        }

        _bindingsBySource = topology.Bindings.ToLookup(b => b.SourceExchangeId, StringComparer.Ordinal);
    }

    public bool IsExchange(string id) => _exchanges.ContainsKey(id);

    public bool IsQueue(string id) => _queues.Contains(id);

    public RoutingPlan Route(string exchangeId, BrokerMessage message)
    {
        if (exchangeId == BrokerTopology.DefaultExchangeId)
        {
            // Default exchange: every queue is bound by its own id. It is not a
            // scenario node, so it contributes no visible routing hop.
            return IsQueue(message.RoutingKey)
                ? new RoutingPlan([], [message.RoutingKey])
                : new RoutingPlan([], []);
        }

        if (!IsExchange(exchangeId))
        {
            throw new InvalidOperationException($"Exchange '{exchangeId}' is not declared.");
        }

        var hops = new List<RouteHop>();
        var queues = new List<string>();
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

                if (IsQueue(binding.DestinationId))
                {
                    // A queue receives at most one copy, however many paths match.
                    if (reachedQueues.Add(binding.DestinationId))
                    {
                        hops.Add(new RouteHop(current, binding.DestinationId, binding.BindingKey));
                        queues.Add(binding.DestinationId);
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

        return new RoutingPlan(hops, queues);
    }
}