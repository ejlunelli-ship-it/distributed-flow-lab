# Chaos Engineering & Incident Response

> **Status:** Planned — Platform & SRE track, milestone **PE-4** (after PE-3, the V2
> fault-injection UI and V3 guided lessons). Design:
> [ADR-018](../adr/ADR-018-platform-sre-simulation.md).

Chaos engineering is **the scientific method applied to reliability**. You state a hypothesis
about steady state ("checkout stays above 99.5% availability if one node dies"), inject a real
failure, and see whether the hypothesis holds. Incident response is what happens when it
doesn't. DFL makes both safe to practise: break things on purpose, get paged, mitigate, and
write the postmortem with an exact timeline as evidence.

## Educational Objective

**What should the student learn?**

1. Design a chaos experiment: a **steady-state hypothesis** expressed as an SLI, a minimal
   **blast radius**, and an **abort condition**.
2. Recognise that a failed hypothesis is a *finding*, not a failure: it shows a weakness before
   real users do.
3. Run an incident: detect it (alert), **mitigate first** (rollback, scale, drain), and only then
   find the root cause.
4. Measure **time to detect** and **time to mitigate**, and see how SLO alerting and release
   strategy affect both.
5. Write a **blameless postmortem** from the timeline: what happened, why, and what changes to
   the *system* prevent a recurrence.

## Architecture

**Chaos experiments** are declared on a scenario and reuse the existing fault vocabulary
(`FaultInjected`, `LatencyInjected`, `PartitionCreated`, `NodeFailed`, …) plus the Kubernetes
actions (`deletePod`, `drainNode`):

```json
"chaosExperiments": [
  { "id": "node-loss", "hypothesis": { "sloId": "checkout-availability", "minSli": 0.995 },
    "startTick": 100, "durationTicks": 150,
    "faults": [ { "faultType": "NodeFailed", "targetNodeId": "node-a" } ],
    "abortIf": { "sloAlert": "page" } }
]
```

The engine starts the experiment at `startTick`, injects its faults, and evaluates the
hypothesis throughout. It ends at `durationTicks`, or early on the abort condition, healing all
injected faults and reporting whether the steady state held.

**Incident drills** connect the [SRE track](./sre-reliability.md) to learner actions:

- a `page` burn-rate alert opens an incident;
- the learner mitigates through `POST /api/v1/simulations/{id}/actions` (`rollback`, `scale`,
  `drainNode`, `deletePod`);
- once the alert resolves, the incident is mitigated, and once the SLI has held for a cool-down
  period, it is resolved.

A **guided drill** (V3 lessons) pauses at key moments to ask "what would you check next?". The
**postmortem view** assembles the timeline from the incident's events.

```mermaid
stateDiagram-v2
  [*] --> Open: BurnRateAlertFired (page)
  Open --> Mitigated: learner action + alert resolves
  Mitigated --> Resolved: SLI healthy for cool-down
  Mitigated --> Open: alert fires again
  Resolved --> [*]
```

## Flow

```mermaid
sequenceDiagram
  autonumber
  participant Eng as Engine
  participant K as Cluster
  participant SLO as SLO evaluator
  participant L as Learner
  Eng->>Eng: ChaosExperimentStarted (node-loss)
  Eng->>K: FaultInjected (NodeFailed node-a)
  K->>K: ClusterNodeNotReady → pods rescheduled, but node-b is full
  SLO-->>Eng: BurnRateAlertFired (page)
  Eng->>Eng: IncidentOpened (from alert)
  Eng->>Eng: ChaosExperimentCompleted (steadyStateHeld=false, aborted)
  L->>K: action: scale (add capacity) / drainNode
  SLO-->>Eng: BurnRateAlertResolved
  Eng->>Eng: IncidentMitigated (timeToMitigateTicks)
  Eng->>Eng: IncidentResolved
```

## Visual Behavior

| Backend event | Visualisation |
|---------------|---------------|
| `ChaosExperimentStarted` | A lab-flask banner shows the hypothesis; the targeted nodes get a hazard outline (the blast radius). |
| `ChaosExperimentCompleted` | A verdict card shows "steady state held" in green or "hypothesis disproven" in amber, with the SLI curve. |
| `IncidentOpened` | An incident bar with a severity and a running timer appears across the top. |
| `IncidentMitigated` | The timer stops for *time to mitigate*; the action that worked is highlighted on the timeline. |
| `IncidentResolved` | A "write postmortem" call to action opens a draft pre-filled from the event timeline. |

## Simulation

**Configuration:** `chaosExperiments[]` on the scenario; incident drills need at least one SLO.
Faults use the V2 fault-injection pipeline; actions use the PE-1 `/actions` endpoint.

**Emitted `SimulationEvent`s:** `ChaosExperimentStarted`, `ChaosExperimentCompleted`,
`IncidentOpened`, `IncidentMitigated`, `IncidentResolved`, plus the fault, Kubernetes and SRE
events they cause ([Event Model §3.8](../02-architecture/event-model.md)).

## Failure Scenarios (experiment catalog)

| Experiment | Hypothesis | Typical finding |
|------------|------------|-----------------|
| Kill one pod | Availability holds | Holds if replicas ≥ 2 and readiness is configured |
| Lose a worker node | Availability holds | Fails when the remaining nodes lack headroom: pods go `Pending` |
| +300 ms latency on a dependency | Latency SLO holds | Fails without timeouts: retries amplify the load |
| Traffic spike ×3 | Availability holds | Fails during autoscaler lag unless there is headroom |
| Partition between services | Degraded but available | Exposes missing circuit breakers / fallbacks |

## Metrics

Experiment verdicts (held / disproven / aborted); per incident: **time to detect** (fault to
alert), **time to mitigate** (alert to mitigated), duration, and error budget consumed.

## Acceptance Criteria

- **Given** an experiment whose SLI stays at or above `minSli`, **then**
  `ChaosExperimentCompleted` reports `steadyStateHeld=true` and every injected fault is healed.
- **Given** an experiment hitting its `abortIf` condition, **then** it ends early with
  `aborted=true` and faults are healed immediately.
- **Given** a `page` alert, **then** exactly one `IncidentOpened` is emitted for it.
- **Given** a learner action after which the alert resolves, **then** `IncidentMitigated`
  carries the action and `timeToMitigateTicks`.
- **Given** the same scenario and the same learner actions at the same ticks, **then** the
  timeline is identical (replayable drills).

## Future Improvements

- Game days: instructor-run multi-learner incidents with roles (incident commander, comms,
  operations) — needs V3 classrooms.
- Randomized chaos schedules, seeded so they stay reproducible.
- Postmortem quality review against a rubric in assessments.

## Related documents

- [ADR-018](../adr/ADR-018-platform-sre-simulation.md)
- [SRE reliability](./sre-reliability.md)
- [Kubernetes](./kubernetes.md)
- [Release strategies](./release-strategies.md)
- [Circuit Breaker](./circuit-breaker.md)
- [Common Mistakes](../06-learning/common-mistakes.md)
- [Platform engineering & SRE learning path](../06-learning/platform-engineering-sre.md)
