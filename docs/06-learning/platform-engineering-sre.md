# Platform Engineering & SRE — Learning Path

> Distributed systems don't only *exchange messages*; they also have to be **kept running**.
> This path teaches the platform side: how Kubernetes keeps services alive, how SRE measures
> "alive enough", how releases limit damage, and how teams respond when things break. Every
> concept maps to `SimulationEvent`s you can watch on the `Timeline`.
>
> **Status:** planned post-MVP track (milestones PE-1 → PE-4); see
> [ADR-018](../adr/ADR-018-platform-sre-simulation.md).

## The big idea: control loops

Everything on this path is a **control loop**: observe, compare with a goal, act, repeat.

```mermaid
flowchart LR
  O[Observe actual state] --> C{Compare with desired state}
  C -->|drift| A[Act: create / kill / shift / scale]
  A --> O
  C -->|in sync| O
```

| Loop | Goal ("desired state") | Action | Where in DFL |
|------|------------------------|--------|--------------|
| ReplicaSet controller | N pods running | create / delete pods | [Kubernetes](../04-features/kubernetes.md) |
| Kubelet | containers healthy | restart with backoff | [Kubernetes](../04-features/kubernetes.md) |
| Endpoints | send traffic only to Ready pods | add / remove endpoints | [Kubernetes](../04-features/kubernetes.md) |
| Autoscaler | CPU near target | change replica count | [Release strategies](../04-features/release-strategies.md) |
| Canary analysis | new version as healthy as old | promote / abort | [Release strategies](../04-features/release-strategies.md) |
| SRE alerting | error budget not burning fast | page a human | [SRE reliability](../04-features/sre-reliability.md) |
| Incident response | SLO restored | rollback / scale / drain | [Chaos & incidents](../04-features/chaos-engineering.md) |

Once you see the loops, Kubernetes stops being a list of YAML objects and becomes a system you
can reason about. Ask of every loop: **how fast does it react, and what happens in between?**

## Stage 1 — Kubernetes core (PE-1)

**Learn:** desired vs observed state, scheduling by requests, liveness vs readiness,
CrashLoopBackOff, Services balancing only over Ready pods, node failure.

**Watch for:** `PodScheduled` → `PodStarted` → `PodReady`; `ProbeFailed` → `PodRestarted` with
growing `backoffMs`; `ClusterNodeNotReady` followed by rescheduling or `PodUnschedulable`.

**Key insight:** a pod that is *running* is not necessarily *serving*. Readiness separates them,
and most "Kubernetes ate my traffic" incidents are really readiness misconfigurations.

## Stage 2 — SRE reliability (PE-2)

**Learn:** SLIs as good ÷ valid events, SLOs, error budgets, burn rate, multi-window alerts.

**Watch for:** the error-budget gauge, and `BurnRateAlertFired` on a fast burn but *not* on a
blip.

**Key insight:** reliability is a budget you spend, not a number you maximise. 100% is the wrong
target, because it leaves no room to change anything.

## Stage 3 — Releases & autoscaling (PE-3)

**Learn:** rolling (`maxSurge` / `maxUnavailable`), blue/green, canary with automatic abort,
autoscaler maths and lag.

**Watch for:** `TrafficShifted` weights; `RolloutRolledBack (canaryAnalysisFailed)`; errors that
appear *before* `AutoscalerScaled` capacity is Ready.

**Key insight:** release strategy sets the **blast radius** of a bad change. Ship the same broken
revision with each strategy and compare the error-budget cost.

## Stage 4 — Chaos & incidents (PE-4)

**Learn:** steady-state hypotheses, blast radius, abort conditions; detect → mitigate → resolve;
blameless postmortems.

**Watch for:** `ChaosExperimentCompleted (steadyStateHeld)`, and the `IncidentOpened` →
`IncidentMitigated` → `IncidentResolved` timer.

**Key insight:** mitigate first, find the root cause second. A rollback that restores the SLO in
two ticks beats a perfect diagnosis that takes twenty.

## Connections to the rest of DFL

- **Retries and Circuit Breakers** ([Architectural Patterns](./architectural-patterns.md))
  decide whether a dependency failure becomes an SLO breach. Chaos experiments expose missing
  ones.
- **Back-pressure** ([Common Mistakes](./common-mistakes.md) §7) is why autoscaling alone cannot
  absorb a spike.
- **Observability** ([Observability](./observability.md)): SLIs are RED metrics (rate, errors,
  duration) promoted to promises.

## Suggested exercises (added to [Exercises](./exercises.md) as each milestone ships)

1. 🟢 Scale a Deployment from 1 to 3 and back; explain every `Pod*` event.
2. 🟡 Break the readiness probe and predict the user-visible impact before running.
3. 🟡 Remove a worker node with and without headroom; find the capacity you need.
4. 🟡 Tune an availability SLO so a blip doesn't page but a bad release does.
5. 🔴 Ship the same bad revision with rolling, blue/green and canary; rank them by budget spent.
6. 🔴 Run the "lose a node" experiment, get paged, mitigate, and write the postmortem.

## Related documents

- [ADR-018](../adr/ADR-018-platform-sre-simulation.md)
- [Kubernetes](../04-features/kubernetes.md)
- [SRE reliability](../04-features/sre-reliability.md)
- [Release strategies](../04-features/release-strategies.md)
- [Chaos engineering & incidents](../04-features/chaos-engineering.md)
- [Distributed Systems primer](./distributed-systems.md)
