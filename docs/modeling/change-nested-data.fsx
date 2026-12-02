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

[Step 1](open-an-account.html) gave each field a type that checks itself. Some rules are about
several fields together. The bank has two kinds of account: a personal account never has a balance
below zero, and a business account may overdraw down to -1000. Neither the kind nor the balance can
check that alone.

This step shows how plain functions let such a rule slip, then makes the account itself a
constrained type, and then uses validated lenses so that a change to one field runs the rule of
every type it sits in. Like step 1, the page is one F# script with every line shown.

## A rule that every change must remember

With plain types, the rule is a function, and every function that changes an account has to call
it:
*)

type Kind =
    | Personal
    | Business

type PlainAccount = { Kind: Kind; Balance: decimal }

let checkBalance (account: PlainAccount) =
    match account.Kind with
    | Personal when account.Balance < 0m -> Error "A personal account cannot be overdrawn"
    | Business when account.Balance < -1000m -> Error "The overdraft limit is 1000"
    | _ -> Ok account

let withdrawPlain amount (account: PlainAccount) =
    checkBalance { account with Balance = account.Balance - amount }

let changeKindPlain kind (account: PlainAccount) = { account with Kind = kind }

let shop = { Kind = Business; Balance = 100m }
let refusedPlain = withdrawPlain 150m { shop with Kind = Personal }
let overdrawn = shop |> withdrawPlain 150m |> Result.map (changeKindPlain Personal)

(*** hide ***)
check "refusedPlain" refusedPlain (Error "A personal account cannot be overdrawn")
check "overdrawn" overdrawn (Ok { Kind = Personal; Balance = -50m })

(**
`withdrawPlain` calls the rule, so `refusedPlain` is an `Error`. `changeKindPlain` does not, so
`overdrawn` is `Ok` with a personal account at -50, the account the rule exists to prevent. The
rule is in one place, but calling it is the job of every function, and of every record expression
such as `{ shop with Kind = Personal }`.

## The account checks itself

Step 1 made a value that cannot be invalid by hiding its case and giving it a `Value_` member. The
same works for a type with several fields. The fields go in a public record, `AccountData`, which
anyone can build. `Account` wraps it in a private case, and its `Value_` setter runs the rule on
the whole record. The setter is plain F#: a `Value_` needs a function that returns `Ok` or `Error`
with a list of reasons, and the validator from step 1 is one way to write it.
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

    type AccountData =
        { Kind: Kind
          Email: Email
          Balance: decimal }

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

let alice: Result<Account, _> =
    ValueLens.TryCreate
        { Kind = Personal
          Email = email
          Balance = 100m }

let inDebt: Result<Account, _> =
    ValueLens.TryCreate
        { Kind = Personal
          Email = email
          Balance = -50m }

(*** hide ***)
check "alice" (alice |> Result.map (ValueLens.Value >> _.Balance)) (Ok 100m)
check "inDebt" inDebt (Error [ Overdrawn ])

(**
`alice` is `Ok` and `inDebt` is `Error [Overdrawn]`. `Result.value` from `FCQRS.Model.Data`
unwraps an `Ok` and raises for an `Error`; the page uses it only for values known to be valid.

An `AccountData` is unchecked: `{ data with Balance = -50m }` compiles and makes one. It becomes an
`Account` only through `Account`'s setter. A function that takes an `Account` therefore receives
one that satisfied the rule when it was made, whichever function made it.

## Changes without lenses

A change now reads the record out, copies it, and makes a new `Account`, which runs the rule. It
cannot be forgotten, because there is no other way to get an `Account`. A change to the email runs
two rules, the email's and then the account's, and the function has to unwrap and rewrap both
levels:
*)

let changeKind kind (account: Account) : Result<Account, _> =
    let (ResultValue data) = account
    ValueLens.TryCreate { data with Kind = kind }

let changeEmail (text: string) (account: Account) : Result<Account, _> =
    let (ResultValue data) = account

    match ValueLens.TryCreate text with
    | Error errors -> Error errors
    | Ok email -> ValueLens.TryCreate { data with Email = email }

(**
Each change function repeats this plumbing. With an address inside the account and a post code
inside the address, each would unwrap and rewrap three levels and run three rules in order.

## A lens is a getter and a setter

A **lens** is a pair of functions for one part of a value: the first reads the part, the second
returns a copy of the value with the part replaced. A getter such as `_.Kind` is F#'s short form of
`fun data -> data.Kind`. These are lenses for the fields of `AccountData`:
*)

open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

let kind_: Lens<AccountData, Kind> =
    (_.Kind), (fun kind data -> { data with Kind = kind })

let balance_: Lens<AccountData, decimal> =
    (_.Balance), (fun balance data -> { data with Balance = balance })

let email_: Lens<AccountData, Email> =
    (_.Email), (fun email data -> { data with Email = email })

(**
A plain lens cannot refuse anything: its setter returns the new value directly. A **validated
lens** has a setter that returns a `Result`. Every `Value_` member is one. `Account.Value_` reads the
`AccountData` out of an account, and makes an account from an `AccountData` or returns the rule's
errors. `Email.Value_` does the same between an email and its text.

## Chaining the rules

`>->` from `FCQRS.Model.Aether.Operators` joins two validated lenses into one that reaches through
both. Setting through the result runs the inner setter first, and the outer one only if the inner
returned `Ok`. A plain lens joins after `Lens.toValidated` turns it into a validated lens that
always succeeds. Each change is one line:
*)

let accountKind_ = Account.Value_ >-> Lens.toValidated kind_
let accountBalance_ = Account.Value_ >-> Lens.toValidated balance_
let emailText_ = Account.Value_ >-> Lens.toValidated email_ >-> Email.Value_

(**
Setting `emailText_` runs one rule per level, from the inside out:

```text
"bob@example.com" -> Email's rules   -> data with the new email
                  -> Account's rule  -> account with the new data
```

`^.` reads through the same chain, and `Optic.map` reads a part, applies a function, and sets the
result through the same rules:
*)

let opened = Result.value alice
let balance = opened ^. accountBalance_

let withdraw amount account =
    Optic.map accountBalance_ (fun balance -> balance - amount) account

let paid = withdraw 30m opened
let refused = withdraw 150m opened

let toBusiness =
    Optic.set accountKind_ Business opened |> Result.bind (withdraw 150m)

let backToPersonal = toBusiness |> Result.bind (Optic.set accountKind_ Personal)

let newEmail = Optic.set emailText_ "alice@example.org" opened
let notAnEmail = Optic.set emailText_ "alice" opened

(*** hide ***)
check "balance" balance 100m
check "paid" (paid |> Result.map (fun a -> a ^. accountBalance_)) (Ok 70m)
check "refused" refused (Error [ Overdrawn ])
check "toBusiness" (toBusiness |> Result.map (fun a -> a ^. accountBalance_)) (Ok -50m)
check "backToPersonal" backToPersonal (Error [ Overdrawn ])
check "newEmail" (newEmail |> Result.map (fun a -> a ^. emailText_)) (Ok "alice@example.org")
check "notAnEmail" notAnEmail (Error [ NotAnEmail ])
check "changeKind" (toBusiness |> Result.bind (changeKind Personal)) (Error [ Overdrawn ])
check "changeEmail" (changeEmail "alice" opened) (Error [ NotAnEmail ])

(**
- `balance` is `100`.
- `paid` is `Ok` with a balance of 70.
- `refused` is `Error [Overdrawn]`: 100 minus 150 is below zero for a personal account.
- `toBusiness` is `Ok` with a balance of -50: a business account may overdraw.
- `backToPersonal` is `Error [Overdrawn]`. Changing the kind never touches the balance, and the
  account rule still ran, because every lens that changes an account goes through `Account.Value_`.
  This is the change `changeKindPlain` let through.
- `newEmail` is `Ok` with the new address.
- `notAnEmail` is `Error [NotAnEmail]`. The email's own rule refused the text, and the account rule
  did not run.

Each rule is written once, in the type it protects. A lens for a new field of `AccountData`, joined
to `Account.Value_`, gets the account rule without its author knowing it exists. A field that is
itself a constrained type adds its own rule to the chain by joining its `Value_`, as `emailText_`
does.

## Where the guarantee ends

- A serializer builds the private case directly and never calls `Value_`, so an account read from
  JSON or a database has not passed the rule. Check data you do not trust with
  `ValueLens.IsValidValue`, which runs the type's own setter again. For an account it runs the
  account rule, not the email's: check each constrained field too.
- `AccountData` carries no guarantee of its own. A function that takes an `AccountData` instead of
  an `Account` receives whatever its caller built.
- `>->` chooses how to join two optics from the type of the one on its right. A lens bound to a name
  has a type. One written inline, as a pair of lambdas inside the `>->` expression, does not yet,
  and the compiler refuses it with FS0043. Bind each optic to a name first.
- An optional part, such as a phone number of type `string option`, is reached with a **prism**,
  such as `Option.value_`. Setting through a prism changes nothing when the part is absent, and
  nothing reports that it did nothing.

These two steps used FCQRS.Model alone. An FCQRS aggregate stores events such as `AccountOpened`
and rebuilds an account from them after a restart: the [CQRS tutorial](../tutorial/open-an-account.html)
builds one for this bank. A process that calls other services and must continue after a crash is a
[workflow](../workflow-tutorial/place-an-order.html).
*)
