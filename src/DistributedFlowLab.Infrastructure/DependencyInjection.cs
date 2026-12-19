using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure.Engine;
using DistributedFlowLab.Infrastructure.Engine.Messaging;
using DistributedFlowLab.Infrastructure.Events;
using DistributedFlowLab.Infrastructure.Messaging;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;
using DistributedFlowLab.Infrastructure.Persistence;
using DistributedFlowLab.Infrastructure.Realtime;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DistributedFlowLab.Infrastructure;

/// <summary>
/// Registers the Infrastructure adapters behind the Application ports:
/// in-memory persistence (EF Core in V1), the sequenced event pipeline
/// (SignalR publisher in Sprint 2), the messaging adapter (ADR-017), and the
/// simulation engine with its per-run behaviors (ADR-007).
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // Persistence (MVP in-memory; singletons so all consumers share state).
        services.AddSingleton<IScenarioRepository, InMemoryScenarioRepository>();
        services.AddSingleton<ISimulationRepository, InMemorySimulationRepository>();
        services.AddSingleton<IEventStore, InMemoryEventStore>();

        // Event pipeline (ADR-009: single emitter mints every sequence;
        // ADR-002: SignalR dispatches to per-simulation groups).
        services.AddSingleton<SignalREventPublisher>();
        services.AddSingleton<IEventPublisher>(sp => sp.GetRequiredService<SignalREventPublisher>());
        services.AddSingleton<ISimulationStatePublisher>(sp => sp.GetRequiredService<SignalREventPublisher>());
        services.AddSingleton<IEventEmitter, SequencedEventEmitter>();

        // Messaging adapter (ADR-003/ADR-017/ADR-019), selected by Messaging:Broker:
        // the deterministic in-memory AMQP model (default; tests and broker-less dev)
        // or the real RabbitMQ broker (Docker Compose sets Messaging__Broker=RabbitMq).
        AddMessageBroker(services, configuration);

        // Simulation engine (ADR-007) and the behaviors that execute a scenario's
        // topology each tick. Add a factory here to teach the engine a new concern.
        services.AddSingleton<ISimulationBehaviorFactory, MessageFlowBehaviorFactory>();
        services.AddSingleton<ISimulationClock, DelaySimulationClock>();
        services.AddSingleton<ChannelSimulationScheduler>();
        services.AddSingleton<ISimulationScheduler>(sp => sp.GetRequiredService<ChannelSimulationScheduler>());
        services.AddSingleton<SimulationRunner>();
        services.AddHostedService<SimulationEngineHostedService>();

        return services;
    }

    private static void AddMessageBroker(IServiceCollection services, IConfiguration configuration)
    {
        var messaging = configuration.GetSection(MessagingOptions.SectionName).Get<MessagingOptions>() ?? new MessagingOptions();
        switch (messaging.Broker)
        {
            case BrokerKind.InMemory:
                services.AddSingleton<IMessageBroker, InMemoryAmqpBroker>();
                break;

            case BrokerKind.RabbitMq:
                services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
                services.AddSingleton<RabbitMqConnectionProvider>();
                services.AddSingleton<IMessageBroker, RabbitMqMessageBroker>();
                break;

            default:
                throw new InvalidOperationException($"Unsupported {MessagingOptions.SectionName}:Broker '{messaging.Broker}'.");
        }
    }
}