using DistributedFlowLab.Domain.Entities;

namespace DistributedFlowLab.Infrastructure.Engine;

/// <summary>
/// Creates the per-run <see cref="ISimulationBehavior"/> for one concern. New
/// concerns (HTTP, Kafka, …) are added by registering another factory — the
/// runner never changes (OCP).
/// </summary>
public interface ISimulationBehaviorFactory
{
    /// <summary>
    /// Returns a behavior for this run, or null when the scenario contains nothing
    /// this concern acts on. Invalid configuration throws
    /// <see cref="Domain.Exceptions.InvalidScenarioException"/>.
    /// </summary>
    ISimulationBehavior? Create(Simulation simulation, Scenario scenario);
}