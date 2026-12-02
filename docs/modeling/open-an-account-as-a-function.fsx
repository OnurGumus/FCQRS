(**
---
title: 3. Open an account as one function
category: Domain modeling
categoryindex: 5
index: 3
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 6.2.0"
#load "../../samples/modeling/fsharp/Account.fs"
#load "../../samples/modeling/fsharp/Opening.fs"
#load "../../samples/modeling/fsharp/OpenAccount.fs"

open FCQRS.Model.Data
open Account
open Opening
open OpenAccount

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 3: Open an account as one function

Opening an account takes the unchecked form from [step 2](validate-input.html), refuses an email
address that another account uses, and grants a bonus for a large first deposit. This step writes
that process as one function from the form to an event or a map of errors, built from smaller
functions that each do one thing.

## The event

The result of a successful opening is an event: a record of what happened, in the past tense. Every
field holds a constrained type, so whatever reads the event does not check it again.

<!-- sample: modeling/fsharp OpenAccount.fs event -->
```fsharp
/// What opening an account produces. It holds only validated values.
type AccountOpened =
    { Holder: HolderName
      Email: Email
      Deposit: Amount
      Bonus: decimal }

/// A deposit of 1000 or more earns a bonus of 10.
let addBonus (opening: ValidatedOpening) : AccountOpened =
    let (ResultValue deposit) = opening.Deposit

    { Holder = opening.Holder
      Email = opening.Email
      Deposit = opening.Deposit
      Bonus = if deposit >= 1000m then 10m else 0m }
```

`addBonus` takes a `ValidatedOpening`, so it cannot receive a negative deposit, and it cannot fail.
Its type says so: it returns an `AccountOpened`, not a `Result`.

## Pass dependencies as functions

Whether an email address is taken depends on the other accounts, which live outside this code. The
process does not read them itself. It takes a function, `emailTaken`, that answers the question, and
the caller decides where the answer comes from.

<!-- sample: modeling/fsharp OpenAccount.fs workflow -->
```fsharp
/// Refuses an email address that another account already uses.
let checkEmail (emailTaken: Email -> bool) (opening: ValidatedOpening) =
    if emailTaken opening.Email then
        Error(Map [ ("email", [ EmailTaken ]) ])
    else
        Ok opening

/// Opening an account: unchecked input in, an event or every error out.
let openAccount emailTaken input =
    validate input
    |> Result.bind (checkEmail emailTaken)
    |> Result.map addBonus
```

Each step runs only if the previous one returned `Ok`. `Result.bind` chains a step that can fail,
and `Result.map` a step that cannot. The errors of every step have the same type, a map from field
name to `AccountError` list, so the chain needs no conversion between them.

## Run it

A set of addresses stands in for the database:
*)

let existing = set [ "bob@example.com" ]
let emailTaken (email: Email) = existing.Contains(ValueLens.Value email)

let alice: UnvalidatedOpening =
    { Holder = " Alice "
      Email = "alice@example.com"
      Deposit = "1200" }

let bob: UnvalidatedOpening =
    { Holder = "Bob"
      Email = "bob@example.com"
      Deposit = "50" }

let opened = openAccount emailTaken alice
let refused = openAccount emailTaken bob

(*** hide ***)
check "opened" (opened |> Result.map (fun e -> e.Bonus)) (Ok 10m)
check "refused" refused (Error(Map [ ("email", [ EmailTaken ]) ]))

(**
`opened` is `Ok` with a bonus of 10. `refused` is `Error (map [("email", [EmailTaken])])`: Bob's
form passed validation, and the second step refused it.

A test passes a function that returns a fixed answer, and a program passes one that queries its
store. The process itself performs no I/O, so the same input always gives the same result.

## Where the guarantee ends

- `emailTaken` answers at the moment it is called. Two requests with the same address can both see
  it free and both succeed. Only a store that enforces the rule, such as a unique index, or one
  owner that decides every request in turn, makes it hold.
- The event is a value in memory. Storing it and keeping its shape readable are a separate job. With
  FCQRS, an aggregate stores events, and its event cases and fields become a persistent contract:
  see [Evolve events](../how-to/evolve-events.html).
- A serializer builds the event's fields without their rules, as [step 1](values-that-are-always-valid.html)
  describes, so check values read from outside again with `ValueLens.IsValidValue`.

The last step, [Change nested state with lenses](change-nested-state-with-lenses.html), updates one
field deep inside an account and runs that field's rules on the way.
*)
