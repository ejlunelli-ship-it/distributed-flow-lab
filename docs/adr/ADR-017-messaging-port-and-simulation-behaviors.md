# ADR-017: Messaging port, in-memory AMQP model, and per-run simulation behaviors

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

Sprint 4 begins with the backlog task "RabbitMQ messaging semantics" (Epic 2): the engine must
emit `MessagePublished → MessageRouted → MessageEnqueued → MessageDequeued → MessageReceived →
MessageProcessed → AckReceived` per AMQP rules. Until now the tick loop
([ADR-007](./ADR-007-background-service-engine.md)) only emitted `TickAdvanced`; it never even
loaded the scenario. Three decisions were needed before any message could move:

1. **The port's shape.** [ADR-003](./ADR-003-rabbitmq.md) decided RabbitMQ semantics come
   from a messaging-adapter **port** with a real broker behind it, and that the engine
   translates the broker's *observed* outcomes into events. It did not define the port.
2. **What backs the port first.** The real RabbitMQ adapter needs `RabbitMQ.Client`, a running
   broker, and Testcontainers in CI. ADR-003 also allows an "in-memory deterministic mode" for
   fast, exact engine tests. Building both at once would make Sprint 4's first increment far
   larger than "one feature at a time" (CLAUDE.md).
3. **How the runner executes a topology.** Messaging is the first of several concerns: HTTP
   (Sprint 4), Kafka (V1), and Circuit Breaker / Saga (V2) follow. A `switch` over concerns
   inside `SimulationRunner` would change with every one of them.

## Decision

### 1. `IMessageBroker`: an AMQP-shaped port in Application

`Application/Abstractions/IMessageBroker.cs` exposes exactly the operations the engine drives:
`DeclareTopologyAsync`, `PublishAsync`, `GetAsync` (basic.get-style, with `autoAck`),
`AckAsync`, and `DeleteTopologyAsync`. All resources are namespaced by `simulationId`.
The contract records live beside it in `BrokerContracts.cs`.

- `PublishAsync` returns a `PublishResult` that lists the **routing hops** taken (exchange →
  queue or exchange → exchange, in routing order) and the **enqueued copies** with their queue
  depths. The engine turns these into `MessageRouted` / `MessageEnqueued`, or
  `MessageDropped` when nothing was routed. The adapter never emits events itself.
- `BrokerTopology.DefaultExchangeId` (`""`) models the AMQP default exchange. A
  `Producer → Queue` edge publishes through it with `routingKey = queueId`.
- Delivery tags are scoped to the consumer's channel and start at 1. Acking an unknown tag is
  an error, as RabbitMQ's `PRECONDITION_FAILED` is.

### 2. `InMemoryAmqpBroker` is the default adapter until the real one lands

`Infrastructure/Messaging/RabbitMq/InMemoryAmqpBroker.cs` reproduces the AMQP rules the MVP
curriculum depends on:

- direct, topic (`*` = one word, `#` = zero or more) and fanout exchanges, plus headers
  exchanges (`x-match` all/any);
- exchange-to-exchange bindings, with cycle termination;
- at most one copy per queue, FIFO queues, and the unacked set.

Routing is breadth-first in binding declaration order, so identical inputs give identical
timelines (NFR-8). The pure match rules live in `AmqpRouting.cs`. The real RabbitMQ adapter
(Sprint 4, next feature) will implement the same port and be verified against a real broker
via Testcontainers. The in-memory model then remains the deterministic engine-test mode
ADR-003 describes.

### 3. Per-run `ISimulationBehavior`s

The runner now loads the scenario and asks every registered `ISimulationBehaviorFactory` for an
`ISimulationBehavior`. A factory returns null when the scenario contains nothing for its
concern. Each behavior is:

- started once before the first tick (it may emit run-start events, e.g. `ConsumerRegistered`);
- invoked after every `TickAdvanced`, so its events share that tick;
- always stopped when the run ends, including on failure, to release broker resources.

A new concern is added by registering a factory; the runner does not change (OCP). Invalid
node configuration raises `InvalidScenarioException` while the behavior is created, which
fails the simulation before any message event is emitted.

`MessageFlowBehavior` runs three phases per tick: **complete** processing (`MessageProcessed`,
then the broker ack and `AckReceived` in manual-ack mode), **deliver** (round-robin across a
queue's competing consumers, bounded by prefetch), and **publish**. Because of this order,
each hop of a message lands on a later tick, which gives the client room to animate every stage.
In auto-ack mode no `AckReceived` is emitted: the broker forgot the message on delivery, and
showing that difference is the lesson.

## Alternatives

### Build the real RabbitMQ adapter first
**Rejected for this increment:** the event translation, the scenario-to-topology mapping, and
the runner seam are needed either way, and they are best proven deterministically first. With
the port fixed, the real adapter is a self-contained follow-up, not a redesign.

### Put AMQP routing in the Domain layer
**Rejected:** ADR-003 makes the real broker the source of truth for routing behavior. Domain
code would present the in-memory model as canonical, so it stays an Infrastructure adapter.

### A port that returns only "routed / not routed"
**Rejected:** the canvas must highlight *which* bindings matched (rabbitmq.md, Visual
Behavior), so the port has to report every routing hop.

### Messaging logic inline in `SimulationRunner`
**Rejected:** it couples the tick loop to every future concern and violates OCP. Behaviors
keep the runner a pure lifecycle and tick driver.

## Consequences

### Positive
- Scenarios composed in the editor now produce the full canonical messaging chain, with
  `correlationId` = message id, ready for the token animations in Sprint 5.
- Engine tests assert exact ordered timelines with no broker running and still finish in
  milliseconds.
- HTTP semantics (next in Sprint 4) plug in as another behavior.

### Negative
- Until the real adapter lands, routing comes from DFL's model rather than an observed broker.
  Mitigation: the model is small, pure, and unit-tested rule by rule, and the real adapter
  will be checked against the same expectations. *Update:* the real adapter landed in
  [ADR-019](./ADR-019-rabbitmq-adapter-observed-routing.md), verified by a shared contract
  suite and an engine parity test.
- Lifecycle commands can still race the tick loop. Behaviors check `Status == Running` before
  each step, so no messaging event follows a terminal transition in practice, but it is not a
  hard guarantee. A per-simulation command/tick lock remains future work.
- The editor's edge inspector only offers a label, so a binding key defaults to the edge
  label when `config.bindingKey` is absent. A dedicated binding-key field is a follow-up.

## Related documents

- [ADR-003: Real RabbitMQ as a messaging adapter](./ADR-003-rabbitmq.md)
- [ADR-007: BackgroundService tick loop](./ADR-007-background-service-engine.md)
- [ADR-009: Event envelope & sequencing](./ADR-009-event-envelope-sequencing.md)
- [RabbitMQ Feature](../04-features/rabbitmq.md)
- [Event Model](../02-architecture/event-model.md)
- [Execution Roadmap](../05-dev/execution-roadmap.md)
