using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

using FluentAssertions;

using RabbitMQ.Client.Exceptions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// The <see cref="IMessageBroker"/> contract against a real RabbitMQ broker
/// (ADR-003, ADR-019): every outcome the in-memory model promises must be what the
/// actual broker does. Plus broker-side checks only a real broker can answer.
/// </summary>
[Collection(RabbitMqBrokerGroup.Name)]
public sealed class RabbitMqMessageBrokerTests : MessageBrokerContractTests
{
    private readonly RabbitMqFixture _fixture;
    private readonly RabbitMqMessageBroker _broker;
    private readonly RabbitMqConnectionProvider _connections;

    public RabbitMqMessageBrokerTests(RabbitMqFixture fixture)
    {
        _fixture = fixture;
        (_broker, _connections) = fixture.CreateBroker();
    }

    protected override IMessageBroker Broker => _broker;

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _broker.DisposeAsync();
        await _connections.DisposeAsync();
    }

    [Fact]
    public async Task Deleting_a_topology_removes_its_queues_and_exchanges_from_the_broker()
    {
        var simulationId = Guid.NewGuid();
        var topology = new BrokerTopology(
            [new ExchangeDeclaration("x", ExchangeType.Fanout)],
            [new QueueDeclaration("q")],
            [new BindingDeclaration("x", "q", string.Empty, new Dictionary<string, string>())]);
        await _broker.DeclareTopologyAsync(simulationId, topology, CancellationToken.None);

        await using var connection = await _fixture.ConnectAsync();
        await using (var probe = await connection.CreateChannelAsync())
        {
            var declared = await probe.QueueDeclarePassiveAsync($"dfl.{simulationId:N}.q.q");
            declared.MessageCount.Should().Be(0, "the namespaced queue exists on the real broker");
        }

        await _broker.DeleteTopologyAsync(simulationId, CancellationToken.None);

        await using var after = await connection.CreateChannelAsync();
        var passiveQueue = () => after.QueueDeclarePassiveAsync($"dfl.{simulationId:N}.q.q");
        (await passiveQueue.Should().ThrowAsync<OperationInterruptedException>())
            .Which.ShutdownReason!.ReplyCode.Should().Be(404);
    }

    [Fact]
    public async Task An_invalid_topology_is_rejected_before_anything_is_declared_on_the_broker()
    {
        var simulationId = Guid.NewGuid();
        var invalid = new BrokerTopology(
            [new ExchangeDeclaration("x", ExchangeType.Direct)],
            [new QueueDeclaration("q")],
            [new BindingDeclaration("x", "ghost", string.Empty, new Dictionary<string, string>())]);

        var declare = () => _broker.DeclareTopologyAsync(simulationId, invalid, CancellationToken.None);
        await declare.Should().ThrowAsync<InvalidOperationException>();

        await using var connection = await _fixture.ConnectAsync();
        await using var probe = await connection.CreateChannelAsync();
        var passiveQueue = () => probe.QueueDeclarePassiveAsync($"dfl.{simulationId:N}.q.q");
        await passiveQueue.Should().ThrowAsync<OperationInterruptedException>();
    }
}