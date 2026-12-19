using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DistributedFlowLab.Integration.Tests;

/// <summary><c>Messaging:Broker</c> selects the adapter the engine drives (ADR-019).</summary>
public sealed class MessageBrokerCompositionTests
{
    /// <summary>Resolves the configured adapter; disposed asynchronously, as the ASP.NET host does.</summary>
    private static async Task<Type> ResolveBrokerTypeAsync(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await using var provider = new ServiceCollection().AddInfrastructure(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IMessageBroker>().GetType();
    }

    [Fact]
    public async Task Defaults_to_the_in_memory_model()
        => (await ResolveBrokerTypeAsync([])).Should().Be<InMemoryAmqpBroker>();

    [Fact]
    public async Task Selects_the_real_broker_when_configured_without_connecting_eagerly()
        => (await ResolveBrokerTypeAsync(new()
        {
            ["Messaging:Broker"] = "RabbitMq",
            ["RabbitMq:Host"] = "unreachable.invalid",
        })).Should().Be<RabbitMqMessageBroker>("the connection opens lazily on first use");
}