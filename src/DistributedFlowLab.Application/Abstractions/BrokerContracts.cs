namespace DistributedFlowLab.Application.Abstractions;

/// <summary>AMQP exchange types (rabbitmq.md — Architecture).</summary>
public enum ExchangeType
{
    Direct,
    Topic,
    Fanout,
    Headers,
}

/// <summary>An exchange to declare, identified by its scenario node id.</summary>
public sealed record ExchangeDeclaration(string Id, ExchangeType Type);

/// <summary>A queue to declare (a <c>Queue</c> or <c>DeadLetterQueue</c> node).</summary>
public sealed record QueueDeclaration(string Id);

/// <summary>
/// A binding from an exchange to a destination — a queue, or another exchange
/// (exchange-to-exchange binding). <paramref name="Arguments"/> are the binding
/// arguments used by <c>headers</c> exchanges (<c>x-match</c> + header pairs).
/// </summary>
public sealed record BindingDeclaration(
    string SourceExchangeId,
    string DestinationId,
    string BindingKey,
    IReadOnlyDictionary<string, string> Arguments);

/// <summary>The per-simulation broker topology derived from a scenario.</summary>
public sealed record BrokerTopology(
    IReadOnlyList<ExchangeDeclaration> Exchanges,
    IReadOnlyList<QueueDeclaration> Queues,
    IReadOnlyList<BindingDeclaration> Bindings)
{
    /// <summary>
    /// The AMQP default (nameless, direct) exchange. Every declared queue is
    /// implicitly bound to it with its own id as the binding key, so publishing
    /// to it with <c>routingKey = queueId</c> targets that queue directly.
    /// </summary>
    public const string DefaultExchangeId = "";
}

/// <summary>A message published to an exchange.</summary>
public sealed record BrokerMessage(
    Guid MessageId,
    string RoutingKey,
    IReadOnlyDictionary<string, string> Headers,
    int SizeBytes);

/// <summary>One routing decision: an exchange forwarded the message along a matched binding.</summary>
public sealed record RouteHop(string SourceExchangeId, string DestinationId, string BindingKey);

/// <summary>A copy of the message placed on a queue, with the depth after enqueueing.</summary>
public sealed record EnqueuedCopy(string QueueId, int QueueDepth);

/// <summary>
/// The observed outcome of a publish: every routing hop taken (in routing order)
/// and every queue that received a copy. A message reaches each queue at most once.
/// </summary>
public sealed record PublishResult(IReadOnlyList<RouteHop> Hops, IReadOnlyList<EnqueuedCopy> Enqueued)
{
    /// <summary>False when no binding matched anywhere — the message is unroutable.</summary>
    public bool IsRouted => Enqueued.Count > 0;
}

/// <summary>
/// A message handed to a consumer. <paramref name="DeliveryTag"/> is scoped to the
/// consumer's channel and starts at 1 (AMQP); <paramref name="QueueDepth"/> is the
/// queue depth after the message was taken.
/// </summary>
public sealed record BrokerDelivery(Guid MessageId, ulong DeliveryTag, int QueueDepth);