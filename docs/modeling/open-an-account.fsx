(**
---
title: 1. Open an account
category: Domain modeling
categoryindex: 5
index: 1
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 7.0.0"

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 1: Open an account

This section models a bank's account opening twice: first with plain F# types, then with the package
FCQRS.Model wherever the plain version lets a mistake through. It uses nothing else from FCQRS: no
actor system, no database, and no aggregate. FCQRS.Model depends only on FSharp.Core and compiles
under Fable, so the same types can run in a browser.

```text
dotnet add package FCQRS.Model
```

The design follows Scott Wlaschin's *Domain Modeling Made Functional*. Every line of code is on this
page, in order, and the page runs as an F# script.

## Plain types accept anything

An account has a holder, an email address, and a balance. The first version uses the types F#
provides:
*)

open System

type PlainAccount =
    { Holder: string
      Email: string
      Balance: decimal }

let openPlain holder email deposit =
    { Holder = holder
      Email = email
      Balance = deposit }

let broken = openPlain "   " "not an email" -50m

(*** hide ***)
check "broken" broken.Balance -50m

(**
`broken` is an account with no name, an address that cannot receive mail, and a negative balance.
Nothing refused it: `string` accepts every string and `decimal` every number.

## A check function protects only the code that calls it

The usual repair is a function that checks an account:
*)

let checkPlain (account: PlainAccount) =
    if String.IsNullOrWhiteSpace account.Holder then
        Error "The holder is blank"
    elif not (account.Email.Contains "@") then
        Error "The email has no @"
    elif account.Balance < 0m then
        Error "The balance is negative"
    else
        Ok account

let firstProblem = checkPlain broken

let alice = openPlain "Alice" "alice@example.com" 100m
let changed = { alice with Email = "alice" }

(*** hide ***)
check "firstProblem" firstProblem (Error "The holder is blank")
check "changed" changed.Email "alice"

(**
Three problems remain:

- `checkPlain broken` reports only `"The holder is blank"`. The form has three mistakes, and the
  person who filled it in learns about them one submission at a time.
- `changed` was made after the check ran, and nothing checks it. Any code that builds or copies a
  `PlainAccount` can skip `checkPlain`.
- A checked account and an unchecked one have the same type, so a function that receives a
  `PlainAccount` cannot tell which it got. It checks again, or trusts and hopes.

The rest of this page removes them in that order, starting with the last two.

## Types that check themselves

A holder's name is not any string: it is trimmed, not blank, and at most 100 characters. If the
name has its own type, and the only way to make a value of that type runs those rules, then every
`HolderName` in the program is valid. A function that receives one does not check it again.

FCQRS.Model writes such a type as a single-case union whose case is `private`, with a static member
`Value_`. `Value_` is a pair of functions: the first reads the inner value, the second makes a
value from it and returns `Ok` or `Error` with a list of reasons. The rules are written with the
validator from `FCQRS.Model.Validation`: `single` runs them on one value, each rule receives the
result of the previous one, and after the first that fails the rest are skipped.
*)

open FCQRS.Model.Data
open FCQRS.Model.Validation

module Domain =

    /// Why a value was refused.
    type AccountError =
        | Blank
        | TooLong of limit: int
        | NotAnEmail
        | NotANumber
        | NotPositive
        | EmailTaken

    type HolderName =
        private
        | HolderName of string

        static member Value_ =
            (fun (HolderName name) -> name),
            (fun (name: string) (_: HolderName) ->
                single (fun t ->
                    t.TestOne name
                    |> t.Trim
                    |> t.NotBlank Blank
                    |> t.MaxLen 100 (TooLong 100)
                    |> t.Map HolderName
                    |> t.End))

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

    /// An amount of money greater than zero.
    type Amount =
        private
        | Amount of decimal

        static member Value_ =
            (fun (Amount amount) -> amount),
            (fun (amount: decimal) (_: Amount) ->
                single (fun t ->
                    t.TestOne amount
                    |> t.Gt 0m NotPositive
                    |> t.Map Amount
                    |> t.End))

open Domain

(**
The types sit in a module because `private` hides the case only from code outside the module that
declares it. Outside `Domain`, `HolderName ""` does not compile. The second argument of each setter
is the current value, which a lens for a record field needs (step 2). These types are made from the
inner value alone, so they ignore it.

`ValueLens.TryCreate` runs the setter. The annotation names the type to create; `_` leaves the
error type to F#, which reads it from the type's `Value_`:
*)

let holder: Result<HolderName, _> = ValueLens.TryCreate " Alice "
let nobody: Result<HolderName, _> = ValueLens.TryCreate "   "
let notAnEmail: Result<Email, _> = ValueLens.TryCreate "alice"

(*** hide ***)
check "holder" (holder |> Result.map ValueLens.Value) (Ok "Alice")
check "nobody" nobody (Error [ Blank ])
check "notAnEmail" notAnEmail (Error [ NotAnEmail ])

(**
`holder` is `Ok` with the name `"Alice"`, without the spaces. `nobody` is `Error [Blank]` and
`notAnEmail` is `Error [NotAnEmail]`.

An account built from these types cannot hold a blank name or an address without an `@`. A copy
cannot either: `{ account with Email = "alice" }` does not compile, because the field needs an
`Email`, and the only way to get one from text runs its rules:
*)

type Account =
    { Holder: HolderName
      Email: Email
      Balance: decimal }

let changeEmail (text: string) (account: Account) =
    ValueLens.TryCreate text
    |> Result.map (fun email -> { account with Email = email })

(**
`ValueLens.Value` reads the inner value back, and so does the pattern `ResultValue`:
*)

let greet (holder: HolderName) =
    let (ResultValue name) = holder
    $"Welcome, {name}"

(*** hide ***)
check "greet" (holder |> Result.map greet) (Ok "Welcome, Alice")

(**
## Reuse another type's rules

An `AccountId` has the rules of `ShortString` from FCQRS.Model (not blank, at most 255 characters)
and none of its own. Its setter cannot fail, so it returns the value instead of a `Result`:
*)

module Ids =

    type AccountId =
        private
        | AccountId of ShortString

        static member Value_ = (fun (AccountId id) -> id), (fun id (_: AccountId) -> AccountId id)

open Ids

let accountId: Result<AccountId, _> = ValueLens.CreateAsResult "ACC-1"
let blankId: Result<AccountId, _> = ValueLens.CreateAsResult "   "

(*** hide ***)
check "accountId" (accountId |> Result.map (ValueLens.Value >> string)) (Ok "ACC-1")
check "blankId" blankId (Error [ EmptyString ])

(**
`CreateAsResult` runs `ShortString`'s rules and then wraps the result: `accountId` is `Ok` and
`blankId` is `Error [EmptyString]`. `ValueLens.Create` wraps a `ShortString` that is already made.

## Report every mistake in a form

A form sends text. It gets its own type, whose fields are the strings as they arrived, and the
result of checking it is another type, whose fields are the checked types. The two records share
field names, so F# infers the one declared last, and a record expression for the other needs a type
annotation.
*)

type OpeningForm =
    { Holder: string
      Email: string
      Deposit: string }

type Opening =
    { Holder: HolderName
      Email: Email
      Deposit: Amount }

let parseDeposit (text: string) : Result<Amount, _> =
    let culture = Globalization.CultureInfo.InvariantCulture

    match Decimal.TryParse(text, culture) with
    | true, amount -> ValueLens.TryCreate amount
    | false, _ -> Error [ NotANumber ]

(**
Chaining the fields with `Result.bind` reads well and has the problem `checkPlain` had: it stops at
the first error.
*)

let validateFirst (form: OpeningForm) : Result<Opening, _> =
    ValueLens.TryCreate form.Holder
    |> Result.bind (fun holder ->
        ValueLens.TryCreate form.Email
        |> Result.bind (fun email ->
            parseDeposit form.Deposit
            |> Result.map (fun deposit ->
                { Holder = holder
                  Email = email
                  Deposit = deposit })))

let wrong: OpeningForm =
    { Holder = ""
      Email = "alice"
      Deposit = "-5" }

let onlyFirst = validateFirst wrong

(*** hide ***)
check "onlyFirst" onlyFirst (Error [ Blank ])

(**
`onlyFirst` is `Error [Blank]`: the email and the deposit were never checked, and the errors do not
say which field they belong to.

The `fieldValidation` computation expression from `FCQRS.Model.Validation` checks every field joined
with `and!`, even after one has failed. `field` names a field's errors, so the result maps each
field name to its errors:
*)

let validate (form: OpeningForm) =
    fieldValidation {
        let! holder = form.Holder |> ValueLens.TryCreate |> field "holder"
        and! email = form.Email |> ValueLens.TryCreate |> field "email"
        and! deposit = form.Deposit |> parseDeposit |> field "deposit"

        return
            ({ Holder = holder
               Email = email
               Deposit = deposit }
            : Opening)
    }

let everyMistake = validate wrong

(*** hide ***)
check
    "everyMistake"
    everyMistake
    (Error(Map [ "deposit", [ NotPositive ]; "email", [ NotAnEmail ]; "holder", [ Blank ] ]))

(**
```text
Error (map [("deposit", [NotPositive]); ("email", [NotAnEmail]); ("holder", [Blank])])
```

`return` runs only when every field passed, so it never sees a missing value.

## The whole process as one function

Opening an account also refuses an email address another account uses, and grants a bonus of 10 for
a first deposit of 1000 or more. Each part is a function, and the process joins them:
*)

type AccountOpened =
    { Holder: HolderName
      Email: Email
      Deposit: Amount
      Bonus: decimal }

let checkEmail (emailTaken: Email -> bool) (opening: Opening) =
    if emailTaken opening.Email then
        Error(Map [ ("email", [ EmailTaken ]) ])
    else
        Ok opening

let addBonus (opening: Opening) : AccountOpened =
    let (ResultValue deposit) = opening.Deposit

    { Holder = opening.Holder
      Email = opening.Email
      Deposit = opening.Deposit
      Bonus = if deposit >= 1000m then 10m else 0m }

let openAccount emailTaken form =
    validate form
    |> Result.bind (checkEmail emailTaken)
    |> Result.map addBonus

(**
`addBonus` takes an `Opening`, so it never sees a negative deposit, and it returns an
`AccountOpened`, not a `Result`: its type says it cannot fail. `checkEmail` does not know where
accounts are stored. It receives a function that answers the question, and the caller decides:
a set in a test, a database query in the program.
*)

let existing = set [ "bob@example.com" ]
let emailTaken (email: Email) = existing.Contains(ValueLens.Value email)

let aliceForm: OpeningForm =
    { Holder = " Alice "
      Email = "alice@example.com"
      Deposit = "1200" }

let bobForm: OpeningForm =
    { Holder = "Bob"
      Email = "bob@example.com"
      Deposit = "50" }

let opened = openAccount emailTaken aliceForm
let refused = openAccount emailTaken bobForm

(*** hide ***)
check "opened" (opened |> Result.map (_.Bonus)) (Ok 10m)
check "refused" refused (Error(Map [ ("email", [ EmailTaken ]) ]))

(**
`opened` is `Ok` with a bonus of 10. `refused` is `Error (map [("email", [EmailTaken])])`: Bob's
form passed validation, and the next function refused it.

## Where the guarantee ends

- A serializer builds the private case directly and never calls `Value_`, so a value read from JSON
  or a database has not passed the rules. Check data you do not trust with
  `ValueLens.IsValidValue`, which runs them again.
- `emailTaken` answers at the moment it is called. Two requests with the same address can both see
  it free. Only a store that enforces the rule, such as a unique index, makes it hold.
- `Unchecked.defaultof<HolderName>` is `null`, as for any union, and `ValueLens.TryCreate` passes it
  as the current value. A setter that reads its second argument fails.

The types FCQRS itself uses follow the same pattern. `ShortString` and `LongString` return a list of
`ModelError`, `Version` a single `ModelError`, and `CID`, `AggregateId`, and `MessageId` wrap a
`ShortString` without a rule of their own, as `AccountId` does.

Each type here checks one value. A rule about several fields together, such as a personal account
that never has a balance below zero, is the subject of [step 2](change-nested-data.html).
*)
