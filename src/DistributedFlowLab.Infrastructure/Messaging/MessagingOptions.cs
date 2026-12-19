namespace DistributedFlowLab.Infrastructure.Messaging;

/// <summary>Which <see cref="Application.Abstractions.IMessageBroker"/> adapter backs simulations.</summary>
public enum BrokerKind
{
    /// <summary>Deterministic in-process AMQP model — no broker needed (tests, local dev).</summary>
    InMemory,

    /// <summary>A real RabbitMQ broker (Docker Compose / production), ADR-019.</summary>
    RabbitMq,
}

/// <summary>Binds the <c>Messaging</c> configuration section (e.g. <c>Messaging__Broker=RabbitMq</c>).</summary>
public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    public BrokerKind Broker { get; set; } = BrokerKind.InMemory;
}