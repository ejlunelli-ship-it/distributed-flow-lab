namespace DistributedFlowLab.Application.Abstractions;

/// <summary>
/// The messaging-adapter port (ADR-003, ADR-017): the AMQP operations the
/// Simulation Engine drives. Resources are namespaced by <c>simulationId</c> so
/// concurrent simulations never share exchanges or queues. The engine translates
/// the <em>observed</em> outcomes (routing hops, enqueued copies, deliveries)
/// into canonical <c>SimulationEvent</c>s — the adapter never emits events itself.
/// <para>
/// Calls for one simulation are issued sequentially by that simulation's tick
/// loop; implementations need not serialize calls within a simulation.
/// </para>
/// </summary>
public interface IMessageBroker
{
    /// <summary>Declares the simulation's exchanges, queues, and bindings.</summary>
    Task DeclareTopologyAsync(Guid simulationId, BrokerTopology topology, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes to <paramref name="exchangeId"/> (or <see cref="BrokerTopology.DefaultExchangeId"/>)
    /// and reports where the broker routed the message.
    /// </summary>
    Task<PublishResult> PublishAsync(Guid simulationId, string exchangeId, BrokerMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the head of <paramref name="queueId"/> for <paramref name="consumerId"/>,
    /// or returns null when the queue is empty. With <paramref name="autoAck"/> the
    /// broker forgets the message on delivery; otherwise it stays unacked until
    /// <see cref="AckAsync"/>.
    /// </summary>
    Task<BrokerDelivery?> GetAsync(Guid simulationId, string queueId, string consumerId, bool autoAck, CancellationToken cancellationToken);

    /// <summary>Positively acknowledges an unacked delivery on the consumer's channel.</summary>
    Task AckAsync(Guid simulationId, string consumerId, ulong deliveryTag, CancellationToken cancellationToken);

    /// <summary>Deletes every resource of the simulation (ADR-003: no broker leaks).</summary>
    Task DeleteTopologyAsync(Guid simulationId, CancellationToken cancellationToken);
}