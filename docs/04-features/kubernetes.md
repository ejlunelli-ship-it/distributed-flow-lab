# Kubernetes (Pods, Deployments, Services, Probes, Scheduling)

> **Status:** Planned — Platform & SRE track, milestone **PE-1** (after the MVP). Design:
> [ADR-018](../adr/ADR-018-platform-sre-simulation.md). Event names below are canonical but are
> added to the code-level catalog only when PE-1 ships.

Kubernetes is DFL's canonical example of a **declarative, self-healing control plane**. Instead
of telling the system *what to do*, you declare *what you want* (three replicas of `checkout`).
Independent control loops keep observing reality and nudging it toward that desired state. DFL
makes those loops visible: you can watch the cluster heal.

## Educational Objective

**What should the student learn?**

After running the Kubernetes scenarios, a learner should be able to:

1. Explain **desired state vs observed state**, and why a reconciliation loop, not a script,
   restores a Deployment after a pod dies.
2. Describe how the **scheduler** places pods by resource *requests*, and why a pod can stay
   `Pending` while the cluster looks half empty.
3. Distinguish **liveness** probes (restart the container) from **readiness** probes (remove
   the pod from Service traffic), and predict what each failure does to users.
4. Recognise **CrashLoopBackOff** as exponential restart backoff, not a separate failure.
5. Explain why a **Service** load-balances only across *Ready* pods, and how that makes
   startups and failures invisible (or visible) to clients.
6. Predict what happens to pods when a **worker node** fails, and how long recovery takes.

## Architecture

Learners place **desired-state objects** on the canvas. **Pods are created by the engine at
runtime**, exactly as Kubernetes controllers create them, and are rendered as chips inside their
`Deployment`.

| DFL Node | Kubernetes concept |
|----------|--------------------|
| `ClusterNode` | Worker node with allocatable CPU/memory |
| `Deployment` | Deployment and its ReplicaSets (one per revision) |
| `KubeService` | ClusterIP Service selecting a Deployment's Ready pods |
| `Ingress` | HTTP entry point routing to Services |
| `Client` (existing) | External traffic source |

Edges:

- `Deployment → ClusterNode`: the Deployment *may be scheduled* on that node. With no such
  edge, any node is eligible.
- `Client|Ingress → KubeService` and `KubeService → Deployment`: the request path. Requests
  reuse the MVP HTTP semantics (`HttpRequestStarted` / `HttpResponseReceived` /
  `HttpRequestFailed` / `HttpRequestTimedOut`), with the serving `podId` in the payload.

```mermaid
flowchart LR
  C[Client] --> I[Ingress]
  I --> S[KubeService: checkout]
  S --> D["Deployment: checkout<br/>replicas: 3"]
  D -.may schedule on.-> N1[ClusterNode: node-a]
  D -.may schedule on.-> N2[ClusterNode: node-b]
  subgraph runtime["created at runtime (not drawn)"]
    P1((pod r1-1)) & P2((pod r1-2)) & P3((pod r1-3))
  end
  D --- runtime
```

### Control loops (engine model)

Each tick the `KubernetesControlPlaneBehavior` runs its controllers in a fixed order, which
keeps runs deterministic:

1. **Kubelet** — advances container start-up (`startupTicks`), runs probes, and restarts failed
   containers with exponential backoff (CrashLoopBackOff, capped).
2. **Endpoints** — a pod joins its Service when its readiness probe passes and leaves when it
   fails.
3. **Autoscaler** — see [Release strategies](./release-strategies.md) (PE-3).
4. **Deployment / ReplicaSet controller** — compares desired and observed replicas and creates
   or deletes pods (rollouts in [Release strategies](./release-strategies.md)).
5. **Scheduler** — places `Pending` pods on the eligible node with the most free CPU, breaking
   ties by node id. A pod that fits nowhere stays `Pending`.

## Flow

Scale-up and steady state:

```mermaid
sequenceDiagram
  autonumber
  participant D as Deployment
  participant Sch as Scheduler
  participant N as ClusterNode
  participant S as KubeService
  D->>D: ReplicaSetScaled (0 → 3)
  D->>Sch: pod r1-1 created (Pending)
  Sch->>N: PodScheduled (r1-1 → node-a)
  N->>N: PodStarted (r1-1)
  N->>S: PodReady (r1-1) — joins endpoints
  Note over S: traffic now reaches r1-1
```

Self-healing after a liveness failure:

```mermaid
sequenceDiagram
  autonumber
  participant N as ClusterNode (kubelet)
  participant S as KubeService
  N->>N: ProbeFailed (r1-2, readiness)
  N->>S: PodNotReady (r1-2) — removed from endpoints
  N->>N: ProbeFailed (r1-2, liveness ×3)
  N->>N: PodRestarted (r1-2, restartCount=1, backoff)
  N->>S: PodReady (r1-2) — back in rotation
```

## Visual Behavior

Every visual is a rendering of a backend `SimulationEvent`
([ADR-006](../adr/ADR-006-backend-source-of-truth.md)).

| Backend event | Canvas animation |
|---------------|------------------|
| `ReplicaSetScaled` | The Deployment's desired-count badge changes; empty "slots" appear or fade. |
| `PodScheduled` | A grey pod chip flies from the Deployment to its `ClusterNode`; the node's CPU bar fills by the request. |
| `PodUnschedulable` | The chip stays parked on the Deployment with a `Pending` tag and the reason on hover. |
| `PodStarted` | The chip turns amber (running, not ready). |
| `PodReady` / `PodNotReady` | The chip turns green and a link to the `KubeService` lights up, or the link drops away. |
| `ProbeFailed` | The chip flashes; the tooltip shows the probe type and failure count. |
| `PodRestarted` | The chip spins; a restart counter increments. Growing gaps between restarts show the backoff. |
| `PodTerminated` | The chip fades out; the reason is shown briefly. |
| `ClusterNodeNotReady` | The node greys out and its pods are marked lost, then rescheduled elsewhere. |

## Simulation

**Configurable parameters** (node `config`):

- `ClusterNode`: `cpuMillicores`, `memoryMi`.
- `Deployment`: `replicas`, `cpuRequest`, `memoryRequest`, `startupTicks`, `failureRate` (fraction
  of requests failing in each pod), `readinessProbe` / `livenessProbe` (`periodTicks`,
  `failureThreshold`), `crashOnStart` (simulates a broken image).
- `KubeService`: `port`, `timeoutMs`.
- `Client`: `requestRatePerTick` (existing).

**Emitted `SimulationEvent`s:** `ReplicaSetScaled`, `PodScheduled`, `PodUnschedulable`,
`PodStarted`, `PodReady`, `PodNotReady`, `ProbeFailed`, `PodRestarted`, `PodTerminated`,
`ClusterNodeNotReady`, `ClusterNodeReady`, plus HTTP events on the request path and the
lifecycle events. See [Event Model §3.7](../02-architecture/event-model.md).

**Learner actions** (`POST /api/v1/simulations/{id}/actions`): `scale`, `cordonNode`,
`drainNode`, `deletePod`.

**Simplifications (stated so learners are not misled):** no namespaces, network policies,
StatefulSets, DaemonSets, persistent volumes or pod priority/preemption in PE-1. Memory
pressure eviction is deferred.

## Failure Scenarios

| Injected condition | What happens | Events observed |
|--------------------|--------------|-----------------|
| Pod deleted (`deletePod`) | The controller notices the missing replica and creates a new pod; desired count is unchanged | `PodTerminated` → `PodScheduled` → `PodStarted` → `PodReady` |
| Liveness keeps failing (`crashOnStart`) | Restarts with growing backoff; the pod never becomes Ready | repeated `PodRestarted` with rising `backoffMs` |
| Readiness failing | The pod stays running but gets no traffic; capacity drops | `PodNotReady`, traffic shifts to the others |
| Worker node failure (`NodeFailed` on a `ClusterNode`) | Its pods are lost and rescheduled on surviving nodes, *if they fit* | `ClusterNodeNotReady` → `PodTerminated (NodeLost)` → `PodScheduled` |
| Requests exceed capacity | Pods stay `Pending`; the Deployment is under-replicated | `PodUnschedulable (Insufficient cpu)` |
| All pods NotReady | The Service has no endpoints; clients see failures | `HttpRequestFailed (503)` |

## Metrics

Derived from the event stream (`MetricSnapshot`, extended for this track):

- `readyReplicas` / desired replicas per Deployment.
- `restarts` — cumulative `PodRestarted`.
- Cluster CPU allocation (sum of requests ÷ allocatable).
- Request success rate and latency, the same HTTP metrics the [SRE track](./sre-reliability.md)
  turns into SLIs.

## Acceptance Criteria

- **Given** a Deployment with `replicas=3` and two nodes with room, **when** the simulation
  starts, **then** exactly three `PodScheduled` events occur, followed by `PodReady` for each
  after `startupTicks`.
- **Given** a running pod is deleted, **when** the controller reconciles, **then** a new pod is
  scheduled and becomes Ready, and the ready count returns to the desired count.
- **Given** a pod whose liveness probe fails `failureThreshold` times, **then** `PodRestarted`
  is emitted and successive restarts are spaced by exponentially growing `backoffMs` up to the
  cap.
- **Given** a pod whose readiness probe fails, **then** no `HttpRequestStarted` targets that
  `podId` until a later `PodReady`.
- **Given** a pod whose requests exceed every node's free CPU, **then** `PodUnschedulable` is
  emitted and the pod is never `PodScheduled`.
- **Given** the same scenario twice, **then** both timelines are identical in
  (`sequence`, `tick`, `type`, source, target, `podId`).

## Future Improvements

- StatefulSets (stable identity, ordered rollout) and PersistentVolumes.
- Pod priority, preemption and memory-pressure eviction.
- NetworkPolicy visualisation (which pods may talk to which).
- Multi-zone topology spread constraints.

## Related documents

- [ADR-018: Simulated Kubernetes control plane](../adr/ADR-018-platform-sre-simulation.md)
- [Release strategies](./release-strategies.md)
- [SRE reliability](./sre-reliability.md)
- [Chaos engineering & incidents](./chaos-engineering.md)
- [REST](./rest.md)
- [Event Model](../02-architecture/event-model.md)
- [Platform engineering & SRE learning path](../06-learning/platform-engineering-sre.md)
