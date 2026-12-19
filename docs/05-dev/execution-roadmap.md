# Execution Roadmap

This document sequences the **engineering execution** of Distributed Flow Lab into
vertical, testable increments. It complements — and never overrides — the canonical
**product** roadmap ([`../01-product/roadmap.md`](../01-product/roadmap.md)) and the
[Backlog](../01-product/backlog.md). Where the product roadmap fixes *what* ships in each
phase (MVP → V1 → V2 → V3 → Future), this document orders *how* the MVP is built, sprint by
sprint, so each step compiles, is tested, and leaves the tree green.

Each sprint ends by running the test gates and synchronizing documentation (backlog,
roadmap, ADRs), per [`../../CLAUDE.md`](../../CLAUDE.md).

## MVP sprints

| Sprint | Deliverable | Backlog epics | Exit criteria |
|--------|-------------|---------------|---------------|
| **S0 — Scaffolding** ✅ | .NET solution (4 layers + 3 test projects), Vite SPA, Docker Compose (`web`,`api`,`rabbitmq`,`postgres`), GitHub Actions CI, `Directory.Build.props` (nullable, warnings-as-errors) | Epic 7 (P0) | `dotnet build`/`npm run build` green; API `GET /health` responds; Docker images build; CI configured |
| **S1 — Event core** ✅ | Domain (`NodeType`, `SimulationStatus`, entities, envelope), Event Catalog, engine `BackgroundService` with tick clock + monotonic `sequence`, lifecycle commands via MediatR, `/api/v1` scenario + simulation endpoints (in-memory persistence), RFC 7807 errors | Epic 2 (P0) | Engine emits `TickAdvanced` + lifecycle events in order; identical event streams across runs (xUnit, 35 tests); live REST flow verified end-to-end |
| **S2 — Realtime streaming** ✅ | `SimulationHub` (per-`simulationId` groups) + `SignalREventPublisher` replacing the null transport, `ReceiveSimulationEvent` / `SimulationStateChanged` pushes, SPA realtime client (auto-reconnect + resubscribe) and Zustand `simulationStore` with strict sequence ordering, dup-drop and gap buffering, live dev panel | Epic 4 (P0) | SignalR contract tests green (events in `sequence` order, group isolation); live verification: gap-free stream, emit→client P95 = 17 ms (NFR-1 ≤ 250 ms) |
| **S3 — Canvas editor** ✅ | React Flow shell (pan/zoom, minimap, controls) controlled by a Zustand `canvasStore`; `NodeType` palette (drag or click to place) grouped from a data-driven `NODE_CATALOG`; edge creation with a curated directional connection matrix + inline rejection reasons (ADR-016); data-driven node/edge inspector with client-side config validation; design tokens (semantic + per-`NodeType` accents, light/dark) and Design-mode app shell + routing (`/editor/new`) | Epic 1 (P0) | User composes `Producer→Exchange→Queue→Consumer` and illegal edges (e.g. `Consumer→Producer`) are rejected inline — proven by a Playwright e2e; 41 Vitest unit/component tests green; typecheck, ESLint, Prettier and `npm run build` clean |
| **S4 — RabbitMQ + REST semantics** 🚧 | ✅ *Messaging semantics (in-memory AMQP model):* `IMessageBroker` port, deterministic `InMemoryAmqpBroker` (direct/topic/fanout/headers, exchange→exchange, default exchange), per-run `ISimulationBehavior` seam, full `MessagePublished→…→AckReceived` chain with competing consumers, prefetch and auto/manual ack (ADR-017). ✅ *Real RabbitMQ adapter:* `RabbitMqMessageBroker` behind the same port, routing observed via confirmed publishes + queue depth and verified against the model, selected by `Messaging:Broker` (Compose: `RabbitMq`); one contract suite runs on both adapters and an engine parity test proves identical timelines on a real broker (Testcontainers, ADR-019). ⏳ *Remaining:* DLX paths (nack / TTL / max-length → `DeadLettered`); HTTP semantics (`HttpRequestStarted/…`) | Epics 2, 3 (P0) | AMQP events match real broker rules (Testcontainers); HTTP events correct |
| **S5 — Animation + inspector + persistence** | Framer Motion message tokens mapped to `eventId`, client-only `AnimationStarted/Finished`, live timeline inspector, EF Core timeline persistence, backfill `?fromSequence=` | Epics 6, 7 (P0) | All five MVP exit criteria in the product roadmap met |

## After the MVP

The canonical product phases continue:

- **Version 1** — Kafka, Redis cache, retry/DLQ, metrics dashboard, scenario save/load, catalog.
  Adds `kafka` + `redis` to the Compose stack and EF Core persistence for scenario/simulation
  metadata.
- **Version 2** — CQRS, Saga, Circuit Breaker, gRPC, fault-injection UI, timeline scrubbing/replay.
- **Version 3** — Event Sourcing, API Gateway, multi-user classrooms, guided lessons, assessments.
- **Future** — collaboration, plugin SDK, marketplace, cloud multi-tenant SaaS.
- **Platform & SRE track** (parallel, post-MVP) — PE-1 Kubernetes core → PE-2 SRE reliability →
  PE-3 release strategies & autoscaling → PE-4 chaos & incidents, each gated on its phase
  dependencies ([ADR-018](../adr/ADR-018-platform-sre-simulation.md), Backlog Epic 9). No
  Compose changes: Kubernetes is simulated in the engine.

## Conventions per sprint

1. Implement one backlog feature at a time; explain the plan before coding.
2. Add tests (unit first; integration via Testcontainers where a broker/DB is involved).
3. Keep the backend warnings-as-errors clean and the SPA type-checked, linted, and formatted.
4. Update the backlog/roadmap and add an ADR when an architectural decision is made.

## Related documents

- [Product Roadmap](../01-product/roadmap.md)
- [Backlog](../01-product/backlog.md)
- [Folder Structure](./folder-structure.md)
- [Technologies](./technologies.md)
- [Testing](./testing.md)
- [ADR-014: Sprint 0 scaffolding](../adr/ADR-014-scaffolding-toolchain-reality.md)
- [ADR-015: OSS dependency pinning](../adr/ADR-015-oss-dependency-pinning.md)
- [ADR-017: Messaging port & simulation behaviors](../adr/ADR-017-messaging-port-and-simulation-behaviors.md)
- [Architecture](../02-architecture/architecture.md)
