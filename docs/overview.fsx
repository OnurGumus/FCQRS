(**
---
title: Overview
category: Overview
categoryindex: 1
index: 1
---
*)

(**
# Why FCQRS

## One model for every job

Many .NET applications map their tables to one object graph, often with Entity Framework. A customer has
addresses, contacts, orders, and a cart. An order has items, an invoice, payments, and shipments. An item
points to a product and a discount. Every change and every screen goes through that one graph.

<a href="img/two-models.png"><img src="img/two-models.png" alt="Left: a traditional Entity Framework graph in which customers, orders, items, invoices, payments, carts, products, and discounts all reference each other. Right: the CQRS split, with separate Customer and Order aggregates on the command side and flat read models such as OrderSummaryDto and CustomerOrdersDto on the query side." width="1400"/></a>

The left side of the picture shows where this leads as the application grows:

- **Changes reach too far.** Cancelling an order loads part of the graph and saves whatever changed. The
  rule that a shipped order cannot be cancelled lives in one of those classes, and two requests can change
  the same order at the same time unless you add concurrency checks.
- **Screens pull in different directions.** The order list, the order page, and the customer page each
  need a different shape. They all join through the same graph, so changing it for one screen affects
  the others.

## Two models

CQRS, Command Query Responsibility Segregation, gives each job its own model. The right side of the
picture shows the split:

- The **command side** is a set of small **aggregates**. Each one owns its data and the rules that protect
  it, refers to other aggregates only by ID, and changes in a transaction of its own.
- The **query side** is a set of **read models**, each shaped for one screen or report. They are flat,
  duplicate data where that helps, and contain no business rules.

## Events connect the two sides

When an aggregate accepts a command, it records what happened as an **event**, such as `OrderShipped`.
Read models are updated from those events.

FCQRS also keeps the events as the aggregate's stored data, which is called **event sourcing**. The
database holds every change in order, and an aggregate's current state is rebuilt from its events. A new
read model can be built from the history that already exists.

## What FCQRS does

You write the rules of each aggregate: which event a command produces, and how an event changes the
state. FCQRS runs one instance per aggregate ID and hands it one command at a time. It stores the events,
rebuilds the state after a restart, and updates your read models. It also runs processes that span
several aggregates as **workflows**: ordinary functions that FCQRS records step by step and resumes
after a restart. Applications written before workflows coordinate with **sagas**, state machines
that react to stored events, which FCQRS still runs. FCQRS runs on Akka.NET and has F#
and C# APIs.

## Learn it by building a bank

There are two tutorials. Start with this one for aggregates, read models, and a workflow that
coordinates them: the parts of an application that decide and record what happened. Start with [the workflow
tutorial](#Learn-workflows-by-building-an-order) for a process that calls other systems, waits, and must
finish after a restart. Neither requires the other.

The CQRS tutorial applies this split to a small bank. Each account is an aggregate, and a statement is a read
model. Every step is a program you run.

1. [Open an account](tutorial/open-an-account.html): commands, events, and the journal.
2. [Withdraw money](tutorial/withdraw-money.html): rules, rejections, and one command at a time.
3. [Restart the bank](tutorial/restart-the-bank.html): loading an account and snapshots.
4. [Show a statement](tutorial/show-a-statement.html): read models and projections.
5. [Transfer money](tutorial/transfer-money.html): a workflow and commands that are safe to repeat.
6. [Add a memo](tutorial/add-a-memo.html): changing events the journal already holds.

## Learn workflows by building an order

The workflow tutorial builds an order that reserves stock, waits for approval, charges the customer,
and ships. Every step is a program you run, and every page shows each line of it.

1. [Place an order](workflow-tutorial/place-an-order.html): a workflow, an activity, and its journal.
2. [Retry the warehouse](workflow-tutorial/retry-the-warehouse.html): retry policies and idempotency
   keys.
3. [Read the clock](workflow-tutorial/read-the-clock.html): a deterministic body and timers.
4. [Wait for approval](workflow-tutorial/wait-for-approval.html): signals and timeouts.
5. [Restart during shipping](workflow-tutorial/restart-during-shipping.html): recovery and replay.
6. [Charge the customer](workflow-tutorial/charge-the-customer.html): commands to an aggregate and
   compensation.
7. [When a step fails for good](workflow-tutorial/when-a-step-fails.html): answers returned as
   values, caught failures, and faulted orders.
8. [Add a step](workflow-tutorial/add-a-step.html): changing a workflow while orders run.
9. [Guard the change](workflow-tutorial/guard-the-change.html): `version`.
10. [Feed orders from a stream](workflow-tutorial/feed-orders-from-a-stream.html): starting
    workflows from an Akka.Streams flow.

## Model a domain without the runtime

The package FCQRS.Model holds the value types, validation, and lenses that FCQRS uses, and depends on
nothing else in FCQRS. The domain modeling section uses it alone, with no actor system or database,
to open a bank account in the style of *Domain Modeling Made Functional*. It requires neither
tutorial.

1. [Values that are always valid](modeling/values-that-are-always-valid.html): single-case unions
   with a private case and a validated lens.
2. [Validate input](modeling/validate-input.html): an unchecked form, every error at once, and
   `all` and `fast`.
3. [Open an account as one function](modeling/open-an-account-as-a-function.html): an event,
   dependencies passed as functions, and `Result` chains.
4. [Change nested state with lenses](modeling/change-nested-state-with-lenses.html): lenses,
   validated lenses, and prisms.

## When to use FCQRS

FCQRS is useful when several callers can change the same data, decisions depend on history, or workflows
must recover after a restart. It adds an event journal, read models that update asynchronously, and an
actor runtime to operate. For an application that only edits and reads rows, a conventional database
application may need less infrastructure.
*)
