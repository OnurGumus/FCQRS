(**
---
title: 2. Keep a rule across fields
category: Domain modeling
categoryindex: 5
index: 2
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 7.0.0"

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 2: Keep a rule across fields

A personal account never goes below zero; a business account may overdraw down to -1000. Neither
the kind nor the balance can check that alone.

## A rule that every change must remember
*)

type Kind =
    | Personal
    | Business

type PlainAccount = { Kind: Kind; Balance: decimal }

let checkBalance (account: PlainAccount) =
    match account.Kind with
    | Personal when account.Balance < 0m -> Error "overdrawn"
    | Business when account.Balance < -1000m -> Error "over the limit"
    | _ -> Ok account

let withdrawPlain amount (account: PlainAccount) =
    checkBalance { account with Balance = account.Balance - amount }

let changeKindPlain kind (account: PlainAccount) = { account with Kind = kind }

let overdrawn =
    { Kind = Business; Balance = 100m }
    |> withdrawPlain 150m
    |> Result.map (changeKindPlain Personal)

(*** hide ***)
check "overdrawn" overdrawn (Ok { Kind = Personal; Balance = -50m })

(**
`overdrawn` is `Ok` with a personal account at -50: `withdrawPlain` called the rule and
`changeKindPlain` forgot to.

## The account checks itself

The account gets a `Value_` like the values in [step 1](open-an-account.html). Its fields are a
public record, and its setter runs the rule on the whole record:
*)

open FCQRS.Model.Data
open FCQRS.Model.Validation

module Domain =

    type AccountError =
        | Blank
        | NotAnEmail
        | Overdrawn
        | OverLimit of limit: decimal

    type Email =
        private
        | Email of string

        static member Value_ =
            (fun (Email address) -> address),
            (fun (address: string) (_: Email) ->
                single (fun t ->
                    t.TestOne address
                    |> t.Trim
                    |> t.NotBlank Blank
                    |> t.IsMail NotAnEmail
                    |> t.Map Email
                    |> t.End))

    type AccountData = { Kind: Kind; Email: Email; Balance: decimal }

    type Account =
        private
        | Account of AccountData

        static member Value_ =
            (fun (Account data) -> data),
            (fun (data: AccountData) (_: Account) ->
                match data.Kind with
                | Personal when data.Balance < 0m -> Error [ Overdrawn ]
                | Business when data.Balance < -1000m -> Error [ OverLimit 1000m ]
                | _ -> Ok(Account data))

open Domain

let email: Email = ValueLens.TryCreate "alice@example.com" |> Result.value

let inDebt: Result<Account, _> =
    ValueLens.TryCreate { Kind = Personal; Email = email; Balance = -50m }

let alice: Account =
    ValueLens.TryCreate { Kind = Personal; Email = email; Balance = 100m } |> Result.value

(*** hide ***)
check "inDebt" inDebt (Error [ Overdrawn ])

(**
`inDebt` is `Error [Overdrawn]`. `Result.value` unwraps a value known to be valid.

## Change a field through `Value_`

`Value_` is a getter and a setter, so it is a lens. `Optic.map` reads the record through it, applies
a record copy, and sets the result back through the account rule:
*)

open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

let withdraw amount account =
    account |> Optic.map Account.Value_ (fun data -> { data with Balance = data.Balance - amount })

let changeKind kind account =
    account |> Optic.map Account.Value_ (fun data -> { data with Kind = kind })

let refused = withdraw 150m alice
let backToPersonal =
    alice
    |> changeKind Business
    |> Result.bind (withdraw 150m)
    |> Result.bind (changeKind Personal)

(*** hide ***)
check "refused" refused (Error [ Overdrawn ])
check "business" (alice |> changeKind Business |> Result.bind (withdraw 150m) |> Result.map (fun a -> (a ^. Account.Value_).Balance)) (Ok -50m)
check "backToPersonal" backToPersonal (Error [ Overdrawn ])

(**
Both are `Error [Overdrawn]`. `backToPersonal` is the change `changeKindPlain` let through: no
function can skip the rule now, because the only way to get an `Account` is its setter.

## Chain the rules

`>->` joins lenses. Setting through the result runs each setter from the inside out, and stops at
the first `Error`. `email_` is a plain lens for the field, lifted with `Lens.toValidated`:
*)

let email_: Lens<AccountData, Email> = (_.Email), (fun email data -> { data with Email = email })

let emailText_ = Account.Value_ >-> Lens.toValidated email_ >-> Email.Value_

let current = alice ^. emailText_
let changed = Optic.set emailText_ "alice@example.org" alice
let notAnEmail = Optic.set emailText_ "alice" alice

(*** hide ***)
check "current" current "alice@example.com"
check "changed" (changed |> Result.map (fun a -> a ^. emailText_)) (Ok "alice@example.org")
check "notAnEmail" notAnEmail (Error [ NotAnEmail ])

(**
```text
"alice" -> Email's rules -> data with the new email -> Account's rule -> account
```

`current` is `"alice@example.com"`, `changed` is `Ok`, and `notAnEmail` is `Error [NotAnEmail]`.
One expression reads and sets an account's email as text, and every rule on the way runs. No type
has a `create` or `value` function.

## Where the guarantee ends

- A serializer skips `Value_`. `ValueLens.IsValidValue` reruns a type's own rule, not the rules of
  the values inside it.
- `AccountData` alone carries no guarantee; take `Account` where the rule matters.
- Bind each optic to a name before `>->`: one written inline fails with FS0043.

An FCQRS aggregate stores events and rebuilds an account from them: the
[CQRS tutorial](../tutorial/open-an-account.html). A process that calls other services and must
continue after a crash is a [workflow](../workflow-tutorial/place-an-order.html).
*)
