# ADR-018: Simulated Kubernetes control plane and an SRE learning track

- **Status:** Accepted (design; implementation is scheduled after the MVP)
- **Date:** 2026-12-19

## Context

DFL teaches the runtime behavior of distributed systems. Learners have asked for DevOps / SRE
content, Kubernetes above all. Kubernetes is itself a distributed system whose most important
behaviors are as invisible on a whiteboard as dead-lettering is:

- a Deployment *reconciling* back to its desired replica count after a pod dies;
- a readiness probe keeping traffic away from a pod that is not yet ready;
- a rolling update trading capacity for safety (`maxSurge` / `maxUnavailable`);
- an autoscaler chasing load;
- an error budget burning down during an incident;
- a canary aborting itself.

The product canon constrains the design:

- **Non-goals** ([Vision](../01-product/vision.md)): DFL is *not* a production orchestrator and
  *not* an infrastructure-as-code / deployment tool. The canvas composes learning `Scenario`s,
  not deployable clusters.
- **Backend authority** ([ADR-006](./ADR-006-backend-source-of-truth.md)): every animation is
  driven by a backend `SimulationEvent`, and replay must be deterministic
  ([ADR-009](./ADR-009-event-envelope-sequencing.md), NFR-8).
- **Engine seam** ([ADR-017](./ADR-017-messaging-port-and-simulation-behaviors.md)): new
  concerns plug in as per-run `ISimulationBehavior`s.
- **Phasing**: the MVP must ship first, so this track must not change MVP scope.

The product owner chose: Kubernetes **simulated in the engine**; a track covering
**Kubernetes core, SRE reliability, incidents & chaos, and CI/CD release strategies**; and
implementation **after the MVP**.

## Decision

### 1. Kubernetes is a deterministic, in-engine model of the control plane

The engine models the Kubernetes control loops the curriculum depends on:

- the **scheduler** (bin-packing on CPU/memory requests, `Pending` when nothing fits);
- the **Deployment/ReplicaSet controllers** (reconcile observed state toward desired state;
  rollout math for `maxSurge` / `maxUnavailable`);
- the **kubelet** (container start, liveness/readiness probes, restart with `CrashLoopBackOff`
  exponential backoff);
- **endpoints** (only Ready pods receive Service traffic);
- the **HorizontalPodAutoscaler** (`desired = ceil(current × currentMetric / targetMetric)`,
  with a stabilization window).

There is no real cluster. This deliberately differs from [ADR-003](./ADR-003-rabbitmq.md)'s
real-broker stance, and the reasons are specific:

- the subject here is the control-loop *algorithms*, which are publicly specified and
  deterministic, rather than a broker's subtle wire-level edge cases;
- a real cluster per learner contradicts the "not an orchestrator" non-goal, costs far more
  per simulation, and is non-deterministic (scheduling races, image pulls), which breaks replay.

Fidelity is protected the way ADR-017 protects AMQP routing: each rule is a pure, unit-tested
function asserted against the documented Kubernetes behavior.

### 2. The canvas authors *desired state*; pods are runtime entities

The core lesson of Kubernetes is **declarative desired state versus observed state**, and the
model mirrors it:

- Learners place **desired-state objects** as nodes. Five new `NodeType`s are planned, added to
  the canonical enum when the first milestone ships:

  | `NodeType` | Models | Key config |
  |------------|--------|------------|
  | `ClusterNode` | A worker node (named to avoid clashing with DFL's `Node` entity) | `cpuMillicores`, `memoryMi` |
  | `Deployment` | Deployment + its ReplicaSets | `replicas`, `cpuRequest`, `startupTicks`, `readinessProbe`, `livenessProbe`, `strategy`, `maxSurge`, `maxUnavailable` |
  | `KubeService` | A ClusterIP Service (named to avoid clashing with the compute `Service`) | `port` |
  | `Ingress` | HTTP entry point with weighted routing (blue/green, canary) | `routes` |
  | `Autoscaler` | HorizontalPodAutoscaler | `minReplicas`, `maxReplicas`, `targetCpuPercent` |

- **Pods are not canvas nodes.** The controllers create them at runtime, so the learner never
  draws one, exactly as in Kubernetes. Pod events take the owning `Deployment` as
  `sourceNodeId`, the hosting `ClusterNode` as `targetNodeId`, and a deterministic `podId`
  (`{deploymentId}-r{revision}-{ordinal}`) in the payload. The client renders pods as chips
  inside their Deployment, derived purely from these events (as queue-depth badges are), so it
  never invents state.
- Traffic reuses the MVP HTTP semantics. `Client|Ingress → KubeService → Deployment` requests
  emit `HttpRequestStarted` / `HttpResponseReceived` with the serving `podId`, load-balanced
  across **Ready** pods only.

### 3. Control loops run as `ISimulationBehavior`s

A `KubernetesControlPlaneBehavior` (registered through ADR-017's factory seam) runs its
sub-controllers in a fixed order each tick:

1. kubelet / probes
2. endpoints
3. autoscaler
4. Deployment / ReplicaSet controller
5. scheduler

A fixed order makes reconciliation deterministic, so two runs of one scenario yield identical
timelines. Learner operational actions (roll out a new revision, roll back, scale, cordon/drain
a node, acknowledge an incident) arrive through a new
`POST /api/v1/simulations/{id}/actions` command. They are applied at the next tick boundary,
the same safe-point rule as lifecycle commands (ADR-007). The request/response contract is
specified in [API Contracts](../02-architecture/api-contracts.md) when the first milestone is
built.

### 4. SLOs are scenario-level definitions evaluated by the engine

An SLO is a *promise about a node's behavior*, not an architecture component, so it is
not a `NodeType`.

- A `Scenario` gains optional `slos[]`, each `{ id, targetNodeId, sli: availability|latency,
  objective, latencyThresholdMs?, windowTicks }`.
- The engine computes each SLI from the events it already emits (HTTP outcomes and latencies).
- It tracks the error budget and fires **multi-window burn-rate alerts**, following the Google
  SRE Workbook, with windows expressed in ticks.
- `MetricSnapshot` gains `sli`, `errorBudgetRemaining` and `readyReplicas`.

### 5. The Event Catalog gains two groups, implemented per milestone

[Event Model](../02-architecture/event-model.md) §3.7 (Platform / Kubernetes) and §3.8
(Reliability / SRE) define the new canonical names and payloads. They are marked
**planned**: `EventTypes.cs` and `web/src/domain/events.ts` gain each name only when its
milestone ships, so no unemitted name enters the code-level catalog early.

### 6. Delivery is a post-MVP track of four milestones

Ordered by dependency (see [Roadmap](../01-product/roadmap.md)):

| Milestone | Scope | Depends on |
|-----------|-------|------------|
| **PE-1** | Kubernetes core | MVP |
| **PE-2** | SRE reliability | PE-1, V1 metrics |
| **PE-3** | Releases & autoscaling | PE-2 |
| **PE-4** | Incidents & chaos | PE-3, V2 fault injection, V3 guided lessons |

## Alternatives

### Real cluster per simulation (kind / k3s), driven through the Kubernetes API
**Rejected:** it contradicts the "not an orchestrator" non-goal and costs a cluster per learner.
Scheduling and image pulls are non-deterministic, which breaks replay and exact tests. It also
gains little teaching fidelity, because the control loops being taught are publicly specified.

### Pods as canvas nodes the learner draws
**Rejected:** it teaches the *opposite* of Kubernetes (imperative pod management). It also
cannot express controllers creating and destroying pods, and ownership by ReplicaSets would turn
into manual wiring.

### SLOs as a `SloMonitor` node
**Rejected:** monitoring tools are not part of the topology being taught. Putting a monitor node
on the canvas would clutter it and blur what the architecture *is* with how it is *measured*.

### Fold the track into the canonical V1–V3 phases
**Rejected:** V1–V3 scope is canonical and already full. A parallel track with explicit
dependency gates adds the content without reinterpreting existing exit criteria.

## Consequences

### Positive
- DFL extends from "how messages flow" to "how platforms keep services running", for a new
  **Platform / SRE Engineer** persona, without new infrastructure.
- Everything stays deterministic and replayable. Chaos experiments and incidents can be scrubbed
  on the timeline like any other run.
- The ADR-017 behavior seam is reused, so the runner and envelope are unchanged.

### Negative
- DFL owns a model of Kubernetes semantics and must keep it truthful. Mitigation: pure,
  rule-by-rule tests against the documented behavior, and an explicit *simplifications* section
  in each feature doc (e.g. no network policies, no StatefulSets in PE-1).
- The `NodeType` enum grows by five, so the palette, connection matrix
  ([ADR-016](./ADR-016-canvas-connection-rules.md)) and node catalog need a new "Platform"
  family.
- The new `/actions` endpoint widens the API surface. It falls under the same validation and
  rate limiting as the fault endpoints (NFR-3).

## Related documents

- [Kubernetes feature](../04-features/kubernetes.md)
- [SRE reliability feature](../04-features/sre-reliability.md)
- [Chaos engineering & incidents feature](../04-features/chaos-engineering.md)
- [Release strategies feature](../04-features/release-strategies.md)
- [Platform engineering & SRE learning path](../06-learning/platform-engineering-sre.md)
- [ADR-017: Messaging port & simulation behaviors](./ADR-017-messaging-port-and-simulation-behaviors.md)
- [ADR-003: Real RabbitMQ adapter](./ADR-003-rabbitmq.md)
- [Roadmap](../01-product/roadmap.md)
