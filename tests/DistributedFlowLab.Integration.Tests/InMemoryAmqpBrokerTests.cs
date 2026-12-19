using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>The contract against the deterministic in-memory AMQP model.</summary>
public sealed class InMemoryAmqpBrokerTests : MessageBrokerContractTests
{
    protected override IMessageBroker Broker { get; } = new InMemoryAmqpBroker();
}