---
title: Concepts
category: Understand
categoryindex: 4
index: 1
---

# Concepts: build the mental model

These pages explain FCQRS decisions and guarantees. Start with the [tutorial](../tutorial/open-an-account.html)
for code you can run, or choose a question below.

<img src="../img/architecture.svg" alt="A command enters an aggregate, stored events flow through the journal to projections and sagas, and queries read a purpose-built read model" width="900"/>

## Start with four questions

Every FCQRS design can be approached through four questions:

1. **What decision is being requested?** A command names the caller's intent, such as `Withdraw 60`.
2. **Which information must be consistent for that decision?** That information belongs inside one
   aggregate boundary.
3. **What fact should be recorded if the decision succeeds?** An event such as `Withdrawn 60`
   becomes part of the permanent history.
4. **What information must callers query?** A projection turns the stored facts into a read model
   shaped for that question.

If one decision needs work owned by several aggregates, a workflow coordinates the steps without
merging their state.

## The vocabulary, in dependency order

- A **command** asks the system to do something. It may be accepted or rejected.
- An **event** records an outcome that has already happened.
- An **aggregate** owns the state and rules required to decide commands for one identity.
- The **journal** is the append-only history of persisted events.
- A **fold** rebuilds current aggregate state by applying those events in order.
- A **projection** consumes journal events and updates query-ready data.
- A **read model** is the data produced by a projection for a particular query or screen.
- A projection's **progress** records the last version of each aggregate it has handled.
- A **workflow** runs work that crosses aggregate or service boundaries as ordinary code, and stores
  the result of each step so it can continue after a restart.
- A **saga**, the mechanism FCQRS offered before workflows, stores the same kind of progress as a
  state machine started by an aggregate's event.
- A [**correlation id**](correlation-ids.html) ties one request to the commands, events, saga steps,
  and projection signal it causes.
- A [**snapshot**](aggregate-lifecycle.html) is a recovery checkpoint. It shortens replay but does not
  replace the journal.
- **Passivation** stops an inactive actor without deleting its journaled history.

These terms describe different responsibilities. In particular, aggregate state, stored events, and
read-model rows are not three names for the same data.

## Choose by the question you are asking

| Question | Read |
|---|---|
| Why separate decisions, history, and queries? | [CQRS and event sourcing](cqrs-and-event-sourcing.html) |
| Where should one business rule live? | [Aggregates and the write side](aggregates.html) |
| How do projections, their progress, and query models differ? | [The read side](read-models.html) |
| How does one request wait for the correct projection? | [Correlation IDs and read-your-writes](correlation-ids.html) |
| How do I model values and validate input without the runtime? | [Domain modeling](../modeling/values-that-are-always-valid.html) |
| How do independent owners coordinate, and resume after a crash? | [Workflows](workflows.html) |
| How does a workflow wait for a signal, run steps together, or call an aggregate? | [Workflow steps](workflow-steps.html) |
| How do workflows start at due times? | [Schedules](schedules.html) |
| How can logic name its operations and leave them to an interpreter? | [Free programs](free-programs.html) |
| How do sagas, the older coordination mechanism, work? | [Sagas](sagas.html) |
| What do defer, snapshot, and passivation each do? | [Deferring, snapshots, and passivation](aggregate-lifecycle.html) |
| What is durable at each point in the complete flow? | [Consistency and recovery](consistency-and-recovery.html) |
| Why did my process stop, and what should I do about it? | [When FCQRS stops the process](process-termination.html) |
| How should C# messages cross the persistence boundary? | [C# interop and serialization](csharp-interop.html) |

## How to use a concept page

Start with a concrete question from your application. Read the matching page, identify the guarantee
and its boundary, then return to your design. Use [Apply](../how-to/index.html) only when you are ready
to turn that decision into code or configuration.
