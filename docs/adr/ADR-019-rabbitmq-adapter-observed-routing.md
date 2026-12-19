# ADR-019: Real RabbitMQ adapter — observed routing, verified against the model

- **Status:** Accepted
- **Date:** 2026-12-19

## Context

[ADR-003](./ADR-003-rabbitmq.md) requires RabbitMQ semantics to come from a **real broker**,
with the engine translating the broker's *observed* behavior into events.
[ADR-017](./ADR-017-messaging-port-and-simulation-behaviors.md) fixed the `IMessageBroker`
port, and shipped a deterministic in-memory AMQP model behind it first.

The port's `PublishAsync` must report **which queues received a copy and along which bindings**:
the canvas highlights the matched bindings, and `MessageRouted` / `MessageEnqueued` carry them.
AMQP gives a publisher no such information. Publisher confirms say only that the broker accepted
the message; `mandatory` returns say only that it went *nowhere*. The real adapter therefore needs
a way to observe routing that is exact, keeps timelines deterministic, and does not quietly fall
back to trusting the model.

## Decision

### 1. Observe copies through queue depth, bracketed by publisher confirms

For each publish, `RabbitMqMessageBroker`:

1. reads the depth of every queue of the simulation (`queue.declare` passive);
2. publishes on a channel with **publisher-confirm tracking**, so the call returns only after
   the broker has routed the message;
3. reads the depths again.

A queue whose depth grew by exactly one received a copy. This is **exact**, not a heuristic: a
simulation's queues are private to it (namespaced `dfl.{simulationId}.q.{nodeId}`) and drained
only by its own tick loop, whose broker calls are sequential (the port contract). Any other
change in depth is reported as an error.

### 2. Explain hops with the shared model, and fail on divergence

The routing BFS moves out of the in-memory adapter into a shared `AmqpTopologyRouter`. The real
adapter uses it to produce the hops (exchange → queue and exchange → exchange, with binding
keys) and the predicted set of queues. If the queues the broker actually filled differ from that
prediction, the publish throws and the simulation **fails**. DFL refuses to animate a route the
broker did not take, which keeps ADR-003's promise that learners never see a wrong model.

### 3. One channel per consumer; client-side ack validation

AMQP delivery tags are per-channel, and the port promises per-consumer tags starting at 1, so
each consumer gets its own channel and uses `basic.get` (pull) for delivery. The adapter tracks
unacked tags and rejects an unknown tag before sending it. The broker would otherwise close the
channel with `PRECONDITION_FAILED`, losing that consumer's other deliveries.

### 4. Namespaced, bounded, cleaned-up resources

- Exchanges and queues are prefixed `dfl.{simulationId:N}` and declared non-durable.
- Each queue carries `x-expires` (default 60 minutes), so a crashed host cannot leak queues
  indefinitely.
- `DeleteTopologyAsync` deletes every queue and exchange on a fresh channel when the run ends.
- An invalid topology is rejected **before** anything is declared.

### 5. Selected by configuration; the model remains the default

`Messaging:Broker` selects `InMemory` (the default: tests, broker-less development) or
`RabbitMq`, which Docker Compose sets. The connection is opened lazily, so the API starts while
the broker is still coming up. Connection settings reuse the existing `RabbitMq:*` keys.

### 6. One contract suite runs against both adapters

The broker tests become an abstract `MessageBrokerContractTests` that runs against both the
in-memory model and a Testcontainers RabbitMQ (same image as Compose). An **engine parity test**
runs one rich scenario on both and requires identical timelines: events, order, ticks, nodes and
payloads such as queue depths, delivery tags and bindings. This is the executable form of the
Sprint 4 exit criterion "AMQP events match real broker rules".

## Alternatives

### Trust the model; use the broker only for storage
**Rejected:** routing would be decided by DFL rather than RabbitMQ, which is exactly the
"caricature" ADR-003 rejects.

### Consume from every queue and infer routing from deliveries
**Rejected:** it changes delivery semantics. Messages would be taken off queues to look at them,
competing with the simulated consumers and breaking FIFO / prefetch behavior.

### Per-simulation virtual host and the management HTTP API
**Rejected for now:** it needs management-plugin credentials and HTTP calls on the hot path. The
plain AMQP depth read is cheaper and needs no extra privileges. Vhost isolation remains an option
if multi-tenancy demands it (V3).

### `mandatory` + basic.return only
**Rejected as the sole signal:** it distinguishes routed from unroutable but cannot tell *which*
queues were reached, so fan-out and binding highlights would be impossible.

## Consequences

### Positive
- Routing on the canvas is what a real RabbitMQ did, and any disagreement with the model is
  surfaced immediately instead of being taught.
- The same scenario yields byte-identical timelines on the real broker and on the model, so
  determinism and replay (ADR-009) survive the move to a real broker.
- The contract suite protects every future adapter or broker upgrade.

### Negative
- Each publish costs 2 × *queues* passive declares plus a confirmed publish. That's fine at
  teaching scale (a handful of queues, ≤ 100 publishes per tick), but it bounds throughput.
  Mitigation if needed: track depths from the adapter's own observations instead of reading
  them before each publish.
- Queue-depth observation assumes nothing else touches a simulation's queues. TTL expiry and
  max-length overflow (the dead-letter feature, next) change depths on their own, so that feature
  must extend the observation to account for them.
- Integration tests now need a running Docker engine (already true in CI on `ubuntu-latest`).

## Related documents

- [ADR-003: Real RabbitMQ as a messaging adapter](./ADR-003-rabbitmq.md)
- [ADR-017: Messaging port & simulation behaviors](./ADR-017-messaging-port-and-simulation-behaviors.md)
- [ADR-009: Event envelope & sequencing](./ADR-009-event-envelope-sequencing.md)
- [RabbitMQ Feature](../04-features/rabbitmq.md)
- [Testing](../05-dev/testing.md)
