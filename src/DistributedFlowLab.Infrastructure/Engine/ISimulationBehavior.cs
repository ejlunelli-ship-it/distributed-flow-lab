namespace DistributedFlowLab.Infrastructure.Engine;

/// <summary>
/// One concern of a running simulation (messaging, HTTP, …) that reacts to the
/// tick clock and emits canonical events (ADR-007: "asks each active node's
/// behavior to react"). An instance is created per run by an
/// <see cref="ISimulationBehaviorFactory"/> and owns that run's state.
/// <para>
/// The runner calls <see cref="StartAsync"/> once before the first tick,
/// <see cref="OnTickAsync"/> after every <c>TickAdvanced</c>, and
/// <see cref="StopAsync"/> exactly once when the run ends for any reason.
/// </para>
/// </summary>
public interface ISimulationBehavior
{
    /// <summary>Prepares resources and emits run-start events, stamped with <paramref name="tick"/>.</summary>
    Task StartAsync(int tick, CancellationToken cancellationToken);

    /// <summary>Executes one tick of the behavior.</summary>
    Task OnTickAsync(int tick, CancellationToken cancellationToken);

    /// <summary>Releases run resources. Must not emit events and must tolerate a failed start.</summary>
    Task StopAsync(CancellationToken cancellationToken);
}