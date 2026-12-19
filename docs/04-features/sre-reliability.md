# SRE Reliability (SLIs, SLOs, Error Budgets, Burn-Rate Alerts)

> **Status:** Planned — Platform & SRE track, milestone **PE-2** (after PE-1 and V1 metrics).
> Design: [ADR-018](../adr/ADR-018-platform-sre-simulation.md).

Site Reliability Engineering turns "is it up?" into a **measurable promise**. An SLI measures
what users experience, an SLO sets the target, and the **error budget** (the unreliability you
are allowed) becomes the currency for deciding between shipping features and fixing reliability.
DFL computes all of this live from the events a simulation already emits, so a learner watches
the budget burn while an incident unfolds.

## Educational Objective

**What should the student learn?**

1. Define an **SLI** as a ratio of good events to valid events (availability, latency under a
   threshold), measured where users feel it, not as CPU usage.
2. Explain an **SLO** (e.g. 99.5% over a window) and why 100% is the wrong target.
3. Compute an **error budget** and reason about spending it (releases, experiments) versus
   protecting it (freezes).
4. Explain why **burn-rate alerting** beats threshold alerting: it pages on fast, budget-
   threatening burns and stays quiet on blips. **Multi-window** alerts catch both fast and slow
   burns.
5. Connect symptoms to causes: the alert fires on the SLO, and the timeline shows *why*.

## Architecture

SLOs are **scenario-level definitions**, not canvas nodes
([ADR-018 §4](../adr/ADR-018-platform-sre-simulation.md)):

```json
"slos": [
  { "id": "checkout-availability", "targetNodeId": "svc-checkout",
    "sli": "availability", "objective": 0.995, "windowTicks": 1000 },
  { "id": "checkout-latency", "targetNodeId": "svc-checkout",
    "sli": "latency", "latencyThresholdMs": 300, "objective": 0.99, "windowTicks": 1000 }
]
```

- **SLI source:** HTTP outcomes on requests *served by* the target node (`KubeService`,
  `Service` or `ApiGateway`). `HttpResponseReceived` with `statusCode < 500` is good; 5xx,
  `HttpRequestFailed` and `HttpRequestTimedOut` are bad. Latency SLIs count responses at or under
  `latencyThresholdMs` as good.
- **Error budget:** `(1 − objective) × valid events in the window`; the remaining fraction is
  exposed as `errorBudgetRemaining`.
- **Burn rate:** the observed error rate ÷ the allowed error rate (`1 − objective`). A burn rate
  of 1 spends the budget exactly over the window.
- **Alerts:** two windows, following the Google SRE Workbook's multiwindow, multi-burn-rate
  recipe, scaled to ticks:

  | Severity | Long window | Short window | Burn-rate threshold |
  |----------|-------------|--------------|---------------------|
  | `page` | 5% of the window | 1/12 of the long window | 14.4 |
  | `ticket` | 30% of the window | 1/12 of the long window | 6 |

  An alert fires only when **both** windows exceed the threshold, and resolves when the short
  window drops below it.

```mermaid
flowchart LR
  E[HTTP events from the run] --> SLI[SLI per tick: good / valid]
  SLI --> EB[Error budget remaining]
  SLI --> BR[Burn rate: short + long windows]
  BR -->|both above threshold| A[BurnRateAlertFired]
  EB -->|reaches 0| X[ErrorBudgetExhausted]
```

## Flow

```mermaid
sequenceDiagram
  autonumber
  participant Svc as KubeService (target)
  participant Eng as SLO evaluator
  Svc->>Eng: HttpResponseReceived / HttpRequestFailed (each tick)
  Eng->>Eng: update SLI + burn rates
  Note over Eng: a bad rollout raises the error rate to 8%
  Eng-->>Svc: BurnRateAlertFired (page, burnRate=16)
  Note over Eng: learner rolls back
  Eng-->>Svc: BurnRateAlertResolved
```

## Visual Behavior

| Backend data / event | Visualisation |
|----------------------|---------------|
| `MetricSnapshot.sli` | A live SLI line against the dashed SLO objective on the reliability panel. |
| `MetricSnapshot.errorBudgetRemaining` | A budget gauge draining from green to amber to red. |
| `BurnRateAlertFired` | A pager badge on the target node (red for `page`, amber for `ticket`) and an alert row in the timeline. |
| `BurnRateAlertResolved` | The badge clears; the alert row shows its duration. |
| `ErrorBudgetExhausted` | The gauge locks red with a "release freeze" banner (the policy lesson). |

## Simulation

**Configuration:** `slos[]` on the scenario (above). Error injection reuses the existing
mechanisms: a Deployment's `failureRate`, `LatencyInjected`, or pod/node failures from
[Kubernetes](./kubernetes.md).

**Emitted `SimulationEvent`s:** `BurnRateAlertFired`, `BurnRateAlertResolved`,
`ErrorBudgetExhausted` ([Event Model §3.8](../02-architecture/event-model.md)). Per-tick SLI
values go in `MetricSnapshot` rather than events, to keep the timeline readable.

## Failure Scenarios

| Condition | What the learner sees | Events observed |
|-----------|-----------------------|-----------------|
| Brief blip (one bad tick) | The SLI dips, the budget barely moves, **no page** | none (this is the point) |
| Bad release: 10% errors | Fast burn; a page within a few ticks | `BurnRateAlertFired (page)` |
| Slow leak: 1% errors | No page, but a `ticket` alert and a steadily draining budget | `BurnRateAlertFired (ticket)` |
| Latency regression only | The availability SLO is fine but the latency SLO burns | alert on the latency SLO only |
| Sustained outage | The budget hits zero | `ErrorBudgetExhausted` |

## Metrics

`MetricSnapshot` gains, per SLO: `sli`, `errorBudgetRemaining`, `burnRateShort`,
`burnRateLong`.

## Acceptance Criteria

- **Given** an availability SLO of 0.99 and an error rate of 0.5%, **then** the burn rate
  reported is 0.5 and no alert fires.
- **Given** a sustained error rate whose burn rate exceeds 14.4 in both page windows, **then**
  exactly one `BurnRateAlertFired` with `severity=page` is emitted, and `BurnRateAlertResolved`
  follows once the short window recovers.
- **Given** a single bad tick within an otherwise healthy window, **then** no `page` alert fires.
- **Given** errors exceeding the whole budget, **then** `ErrorBudgetExhausted` is emitted once
  per window.
- **Given** the same scenario twice, **then** SLI series and alert events are identical.

## Future Improvements

- Error-budget policies that gate releases automatically (ties into canary analysis).
- Composite and dependency-aware SLOs (a user journey across several services).
- Alert-fatigue exercise: compare threshold alerts with burn-rate alerts on the same run.

## Related documents

- [ADR-018](../adr/ADR-018-platform-sre-simulation.md)
- [Kubernetes](./kubernetes.md)
- [Release strategies](./release-strategies.md)
- [Chaos engineering & incidents](./chaos-engineering.md)
- [Observability](../06-learning/observability.md)
- [Platform engineering & SRE learning path](../06-learning/platform-engineering-sre.md)
