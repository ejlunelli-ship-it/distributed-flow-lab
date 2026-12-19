using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Domain.Entities;

namespace DistributedFlowLab.Infrastructure.Engine.Messaging;

/// <summary>Creates a <see cref="MessageFlowBehavior"/> when the scenario publishes or consumes messages.</summary>
public sealed class MessageFlowBehaviorFactory : ISimulationBehaviorFactory
{
    private readonly IMessageBroker _broker;
    private readonly IEventEmitter _events;

    public MessageFlowBehaviorFactory(IMessageBroker broker, IEventEmitter events)
    {
        _broker = broker;
        _events = events;
    }

    public ISimulationBehavior? Create(Simulation simulation, Scenario scenario)
    {
        var topology = MessagingTopology.Build(scenario);
        return topology.IsEmpty ? null : new MessageFlowBehavior(simulation, topology, _broker, _events);
    }
}