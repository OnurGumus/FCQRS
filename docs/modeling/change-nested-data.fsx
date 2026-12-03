(**
---
title: 2. Keep a rule across fields
category: Domain modeling
categoryindex: 5
index: 2
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 7.1.0"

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

    /// No rule of its own yet. Adding one later changes no field type and no caller.
    type Balance =
        private
        | Balance of decimal

        static member Value_ =
            (fun (Balance amount) -> amount),
            (fun (amount: decimal) (_: Balance) -> (Ok(Balance amount): Result<_, AccountError list>))

    type AccountData = { Kind: Kind; Email: Email; Balance: Balance }

    type Account =
        private
        | Account of AccountData

        static member Value_ =
            (fun (Account data) -> data),
            (fun (data: AccountData) (_: Account) ->
                let (ResultValue balance) = data.Balance

                match data.Kind with
                | Personal when balance < 0m -> Error [ Overdrawn ]
                | Business when balance < -1000m -> Error [ OverLimit 1000m ]
                | _ -> Ok(Account data))

open Domain

let email: Email = ValueLens.TryCreate "alice@example.com" |> Result.value
let balanceOf amount : Balance = ValueLens.TryCreate amount |> Result.value

let inDebt: Result<Account, _> =
    ValueLens.TryCreate { Kind = Personal; Email = email; Balance = balanceOf -50m }

let alice: Account =
    ValueLens.TryCreate { Kind = Personal; Email = email; Balance = balanceOf 100m }
    |> Result.value

(*** hide ***)
check "inDebt" inDebt (Error [ Overdrawn ])

(**
`inDebt` is `Error [Overdrawn]`. `Result.value` unwraps a value known to be valid.

`Balance` has no rule today, and its setter always returns `Ok`. It is wrapped anyway: a rule added
later, such as a maximum, goes into its `Value_`, and `AccountData`, its stored shape, and every
caller stay as they are.

## Change fields through `Value_`

`ValueLens.Map` applies a function to the inner value and makes the type again, so its rules run.
`ValueLens.Bind` does the same with a function that can refuse. A change to a constrained field is a
`Bind` on the account around a `Map` or `TryCreate` on the field:
*)

let changeKind kind (account: Account) =
    account |> ValueLens.Map(fun data -> { data with Kind = kind })

let withdraw amount (account: Account) =
    account
    |> ValueLens.Bind(fun data ->
        data.Balance
        |> ValueLens.Map(fun balance -> balance - amount)
        |> Result.map (fun balance -> { data with Balance = balance }))

let changeEmail text (account: Account) =
    account
    |> ValueLens.Bind(fun data ->
        ValueLens.TryCreate text |> Result.map (fun email -> { data with Email = email }))

let refused = withdraw 150m alice
let overdraft = alice |> changeKind Business |> Result.bind (withdraw 150m)
let backToPersonal = overdraft |> Result.bind (changeKind Personal)
let notAnEmail = changeEmail "alice" alice

(*** hide ***)
let amountOf (account: Account) =
    let (ResultValue data) = account
    ValueLens.Value data.Balance

check "refused" refused (Error [ Overdrawn ])
check "overdraft" (overdraft |> Result.map amountOf) (Ok -50m)
check "backToPersonal" backToPersonal (Error [ Overdrawn ])
check "notAnEmail" notAnEmail (Error [ NotAnEmail ])
check "changed" (changeEmail "alice@example.org" alice |> Result.map (fun (ResultValue data) -> ValueLens.Value data.Email)) (Ok "alice@example.org")

(**
```text
"alice" -> Email's rules -> data with the new email -> Account's rule -> account
```

`refused` is `Error [Overdrawn]`. `overdraft` is `Ok` at -50, because a business account may
overdraw, and `backToPersonal` is `Error [Overdrawn]`: the change `changeKindPlain` let through. No
function can skip the rule, because the only way to get an `Account` is its setter. `notAnEmail` is
`Error [NotAnEmail]`, and the account rule did not run. No type has a `create` or `value` function.

## One lens for a path used everywhere

`Value_` is a getter and a setter, so it is a lens. `>->` from `FCQRS.Model.Aether.Operators` joins it
with a lens for a field, and the result reads and sets an account's email as text with every rule on
the way:
*)

open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

let email_: Lens<AccountData, Email> = (_.Email), (fun email data -> { data with Email = email })
let emailText_ = Account.Value_ >-> Lens.toValidated email_ >-> Email.Value_

let current = alice ^. emailText_
let viaLens = Optic.set emailText_ "alice" alice

(*** hide ***)
check "current" current "alice@example.com"
check "viaLens" viaLens (Error [ NotAnEmail ])

(**
`current` is `"alice@example.com"` and `viaLens` is `Error [NotAnEmail]`.

## Where the guarantee ends

- A serializer skips `Value_`. `ValueLens.IsValidValue` reruns a type's own rule, not the rules of
  the values inside it.
- `AccountData` alone carries no guarantee; take `Account` where the rule matters.
- Bind each optic to a name before `>->`: one written inline fails with FS0043.

An FCQRS aggregate stores events and rebuilds an account from them: the
[CQRS tutorial](../tutorial/open-an-account.html). A process that calls other services and must
continue after a crash is a [workflow](../workflow-tutorial/place-an-order.html).
*)
