# Release Strategies & Autoscaling (Rolling, Blue/Green, Canary, HPA)

> **Status:** Planned — Platform & SRE track, milestone **PE-3** (after PE-2). The rolling
> update itself ships with PE-1 ([Kubernetes](./kubernetes.md)), because a Deployment needs it.
> Design: [ADR-018](../adr/ADR-018-platform-sre-simulation.md).

Most outages begin with a change. Release strategies decide **how much risk each change carries
and how quickly a bad one is undone**. Autoscaling decides whether capacity keeps up with
demand. DFL lets a learner ship a deliberately broken revision under each strategy and compare
the blast radius on the same SLO.

## Educational Objective

**What should the student learn?**

1. Explain how a **rolling update** replaces pods in batches bounded by `maxSurge` and
   `maxUnavailable`, and how readiness gates each step.
2. Compare **Recreate**, **Rolling**, **Blue/Green** and **Canary** on downtime, extra capacity,
   blast radius and rollback speed.
3. Explain why a **canary** paired with SLO-based analysis can abort a bad release automatically,
   and why that needs good SLIs ([SRE reliability](./sre-reliability.md)).
4. Describe how the **HorizontalPodAutoscaler** computes desired replicas and why stabilization
   windows prevent flapping.
5. Recognise that **autoscaling has lag** (metric delay plus pod startup), so it complements
   headroom and load shedding rather than replacing them.

## Architecture

| Strategy | How it is modelled | Traffic control |
|----------|--------------------|-----------------|
| `Recreate` | Scale the old ReplicaSet to 0, then the new one to N | Downtime between the two |
| `RollingUpdate` | Old and new ReplicaSets stepped by `maxSurge` / `maxUnavailable` | The Service balances over Ready pods of both revisions |
| `BlueGreen` | The new revision is brought fully up beside the old one, then traffic switches | `Ingress` weights flip from 0/100 to 100/0 |
| `Canary` | A small new ReplicaSet receives a weighted share, stepped through `steps[]` | `Ingress` weights, e.g. 5% → 25% → 50% → 100% |

A learner starts a release with the action `rollout { deploymentId, revisionConfig }` (for
example, a higher `failureRate` to simulate a bad build). They can also `rollback` at any time.

**Canary analysis:** after each step's `pauseTicks`, the engine checks the canary's SLI against
the stable revision's. If the canary's error rate exceeds the stable rate by more than
`maxErrorRateDelta`, or a burn-rate alert fires, the release is aborted and traffic returns to
stable.

**Autoscaler:** `desiredReplicas = ceil(currentReplicas × currentCpu / targetCpu)`, clamped to
`[minReplicas, maxReplicas]`. Scale-down uses the highest recommendation within the
stabilization window, so a brief dip doesn't shed capacity. CPU per pod is derived from the
request load each pod serves.

```mermaid
flowchart LR
  C[Client] --> I[Ingress]
  I -->|95%| S1[KubeService: stable] --> D1[Deployment r1]
  I -->|5%| S2[KubeService: canary] --> D2[Deployment r2]
  A[Autoscaler] -. scales .-> D1
```

## Flow

Canary with an automatic abort:

```mermaid
sequenceDiagram
  autonumber
  participant L as Learner
  participant D as Deployment
  participant I as Ingress
  participant E as SLO evaluator
  L->>D: action: rollout r2 (canary)
  D->>D: RolloutStarted (r2, Canary)
  D->>I: TrafficShifted (r2 = 5%)
  E-->>D: canary error rate 9% vs stable 0.2%
  D->>I: TrafficShifted (r2 = 0%)
  D->>D: RolloutRolledBack (r2 → r1, reason: canaryAnalysisFailed)
```

## Visual Behavior

| Backend event | Canvas animation |
|---------------|------------------|
| `RolloutStarted` | The Deployment shows a revision ribbon (r1 → r2) and the strategy name. |
| `RolloutProgressed` | A progress bar shows updated / ready replicas; new-revision pod chips take a different shade. |
| `TrafficShifted` | Ingress edge thickness and percentage labels animate to the new weights. |
| `RolloutCompleted` | The old shade disappears and the ribbon settles on the new revision. |
| `RolloutRolledBack` | The ribbon reverses with the abort reason; new-revision chips fade out. |
| `AutoscalerScaled` | The Autoscaler node shows `current / target` CPU and an arrow to the Deployment with the replica change. |

## Simulation

**Configurable parameters:**

- `Deployment`: `strategy` (`RollingUpdate|Recreate|BlueGreen|Canary`), `maxSurge`,
  `maxUnavailable`, `canary.steps[]` (`weightPercent`, `pauseTicks`),
  `canary.maxErrorRateDelta`.
- `Autoscaler`: `minReplicas`, `maxReplicas`, `targetCpuPercent`, `scaleDownStabilizationTicks`;
  edge `Autoscaler → Deployment`.
- `Client`: `requestRatePerTick`, optionally a `loadProfile` (step, ramp or spike) to exercise
  the autoscaler.

**Emitted `SimulationEvent`s:** `RolloutStarted`, `RolloutProgressed`, `RolloutCompleted`,
`RolloutRolledBack`, `TrafficShifted`, `AutoscalerScaled`, plus the pod events from
[Kubernetes](./kubernetes.md) ([Event Model §3.7](../02-architecture/event-model.md)).

## Failure Scenarios

| Release | Bad revision under… | What the learner observes |
|---------|---------------------|---------------------------|
| `Recreate` | any revision | A full outage window during the switch, even for a *good* release |
| `RollingUpdate` | `failureRate=0.5` | Errors grow as more pods roll; readiness doesn't catch app-level errors |
| `RollingUpdate` | `crashOnStart` | The rollout stalls: new pods never become Ready, and `maxUnavailable` protects capacity |
| `BlueGreen` | `failureRate=0.5` | 100% of users hit the bad version at once, but rollback is one weight flip |
| `Canary` | `failureRate=0.5` | Only about 5% of requests fail, and the analysis aborts automatically |
| Autoscaling | traffic spike | Errors and latency rise *before* new pods are Ready, which shows the lag |

## Metrics

Per Deployment: `readyReplicas` by revision, rollout progress, traffic weight by revision,
autoscaler current vs target CPU. The SLO metrics come from [SRE reliability](./sre-reliability.md).

## Acceptance Criteria

- **Given** `replicas=4`, `maxSurge=1`, `maxUnavailable=0`, **when** a rolling update runs,
  **then** total pods never exceed 5 and Ready pods never drop below 4.
- **Given** a new revision whose pods never become Ready, **then** the rollout never completes
  and the old revision keeps serving at least `replicas − maxUnavailable` pods.
- **Given** a canary whose error rate exceeds stable by more than `maxErrorRateDelta`, **then**
  `TrafficShifted (0%)` and `RolloutRolledBack (reason: canaryAnalysisFailed)` are emitted.
- **Given** a blue/green release, **then** exactly one `TrafficShifted` moves 100% of traffic,
  and only after every new pod is Ready.
- **Given** CPU at twice the target with 3 replicas, **then** `AutoscalerScaled` requests 6
  (clamped to `maxReplicas`).
- **Given** a load dip shorter than `scaleDownStabilizationTicks`, **then** no scale-down occurs.

## Future Improvements

- Feature flags as a release lever independent of deployment.
- Progressive delivery with automated promotion as well as abort.
- Vertical autoscaling and cluster autoscaling (adding `ClusterNode`s under pressure).
- A GitOps view: a commit triggering the rollout, with drift detection.

## Related documents

- [ADR-018](../adr/ADR-018-platform-sre-simulation.md)
- [Kubernetes](./kubernetes.md)
- [SRE reliability](./sre-reliability.md)
- [Chaos engineering & incidents](./chaos-engineering.md)
- [Deployment (how DFL itself ships)](../05-dev/deployment.md)
- [Platform engineering & SRE learning path](../06-learning/platform-engineering-sre.md)
