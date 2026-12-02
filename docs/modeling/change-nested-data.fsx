(**
---
title: 2. Change nested data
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
# Step 2: Change nested data

[Step 1](open-an-account.html) made values that check themselves when they are created. An account
that is already open also changes: the holder moves, and the post code of the address changes. This
step shows where plain update functions let a rule slip, and how validated lenses from FCQRS.Model
run every level's rule on every change. Like step 1, the page is one F# script with every line
shown.

## An address whose rule spans two fields

A post code has its own rule: it is made of digits. The address adds a rule that neither field can
check alone: a Norwegian post code has four digits and a Swedish one five.
*)

open FCQRS.Model.Data
open FCQRS.Model.Validation

module Domain =

    type AccountError =
        | Blank
        | NotDigits
        | PostCodeLength of expected: int

    type PostCode =
        private
        | PostCode of string

        static member Value_ =
            (fun (PostCode code) -> code),
            (fun (code: string) (_: PostCode) ->
                single (fun t ->
                    t.TestOne code
                    |> t.Trim
                    |> t.NotBlank Blank
                    |> t.IsDigit NotDigits
                    |> t.Map PostCode
                    |> t.End))

open Domain

type Country =
    | Norway
    | Sweden

type Address = { Country: Country; PostCode: PostCode }

type Account = { Holder: string; Address: Address }

let checkAddress (address: Address) : Result<Address, _> =
    let (ResultValue code) = address.PostCode
    let expected = if address.Country = Norway then 4 else 5

    if String.length code = expected then
        Ok address
    else
        Error [ PostCodeLength expected ]

let oslo: PostCode = ValueLens.TryCreate "0150" |> Result.value

let account =
    { Holder = "Alice"
      Address = { Country = Norway; PostCode = oslo } }

(**
`Result.value` from `FCQRS.Model.Data` unwraps an `Ok` and raises for an `Error`. It is used here
only for a value that is known to be valid.

## Plain update functions repeat the plumbing

Changing the post code from text takes four steps: make a `PostCode`, copy the address with it,
check the address, and copy the account with the new address. Changing the country takes the same
copies and the same check:
*)

let changePostCode (text: string) (account: Account) =
    match ValueLens.TryCreate text with
    | Error errors -> Error errors
    | Ok postCode ->
        { account.Address with PostCode = postCode }
        |> checkAddress
        |> Result.map (fun address -> { account with Address = address })

let changeCountry (country: Country) (account: Account) =
    let address = { account.Address with Country = country }
    Ok { account with Address = address } : Result<_, AccountError list>

let fiveDigits = changePostCode "01500" account
let moved = changeCountry Sweden account

(*** hide ***)
check "fiveDigits" fiveDigits (Error [ PostCodeLength 4 ])
check "moved" (moved |> Result.map (_.Address.Country)) (Ok Sweden)

(**
`fiveDigits` is `Error [PostCodeLength 4]`: `changePostCode` ran the address rule. `changeCountry`
did not, so `moved` is `Ok` with a Swedish address and a four-digit post code, the account the rule
exists to prevent.

Each change function has to know every rule above the field it changes, and each copies every level
by hand. With more levels and more fields, every new function is another place to forget one.

## A lens is a getter and a setter

A **lens** is a pair of functions for one part of a value: the first reads the part, the second
returns a copy of the value with the part replaced. `>->` from `FCQRS.Model.Aether.Operators` joins
two lenses into one that reaches through both, and `^.` reads with it. A getter such as
`_.Address` is F#'s short form of `fun account -> account.Address`:
*)

open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

let address_: Lens<Account, Address> =
    (_.Address),
    (fun address account -> { account with Address = address })

let postCode_: Lens<Address, PostCode> =
    (_.PostCode),
    (fun postCode address -> { address with PostCode = postCode })

let country_: Lens<Address, Country> =
    (_.Country),
    (fun country address -> { address with Country = country })

let accountCountry_ = address_ >-> country_
let country = account ^. accountCountry_
let swedish = Optic.set accountCountry_ Sweden account

(*** hide ***)
check "country" country Norway
check "swedish" swedish.Address.Country Sweden

(**
`swedish` has the same problem as `moved`. A plain lens removes the copying, not the checking: its
setter returns the new value directly, so it has no way to refuse one.

## A validated lens can refuse

A **validated lens** has a setter that returns a `Result`. The `Value_` member of `PostCode` is one:
its getter reads the text, and its setter makes a `PostCode` from text or returns the post code's
errors. That is the pair `ValueLens.TryCreate` runs.

The address rule belongs where an address is stored, so the lens that stores an address in an
account runs it:
*)

let checkedAddress_: ValidatedLens<Account, Address, _> =
    (_.Address),
    (fun address account ->
        checkAddress address
        |> Result.map (fun address -> { account with Address = address }))

(**
`>->` joins two validated lenses: setting through the result runs the inner setter first, and the
outer one only if the inner returned `Ok`. A plain lens joins after `Lens.toValidated` turns it into
a validated lens that always succeeds. Each change is now one line:
*)

let postCodeText_ =
    checkedAddress_ >-> Lens.toValidated postCode_ >-> PostCode.Value_
let countryOf_ = checkedAddress_ >-> Lens.toValidated country_

(**
Setting `postCodeText_` runs one rule per level, from the inside out:

```text
"01500" -> PostCode's rules -> address with the new post code
        -> the address rule -> account with the new address
```
*)

let current = account ^. postCodeText_
let newCode = Optic.set postCodeText_ "0151" account
let letters = Optic.set postCodeText_ "01a0" account
let tooLong = Optic.set postCodeText_ "01500" account
let toSweden = Optic.set countryOf_ Sweden account

(*** hide ***)
check "current" current "0150"
check "newCode" (newCode |> Result.map (fun a -> a ^. postCodeText_)) (Ok "0151")
check "letters" letters (Error [ NotDigits ])
check "tooLong" tooLong (Error [ PostCodeLength 4 ])
check "toSweden" toSweden (Error [ PostCodeLength 5 ])

(**
- `current` is `"0150"`: reading goes through the same chain.
- `newCode` is `Ok` with the post code `"0151"`.
- `letters` is `Error [NotDigits]`. The post code's own rule refused the text, and the address rule
  did not run.
- `tooLong` is `Error [PostCodeLength 4]`. The text is a valid post code, and the address rule
  refused it for Norway.
- `toSweden` is `Error [PostCodeLength 5]`. Changing the country never touches the post code, and
  the address rule still ran, because every change to the address goes through `checkedAddress_`.

The address rule is written once. A lens for another field of the address, such as a city, joined
to `checkedAddress_`, gets it without its author knowing it exists. Moving to Sweden changes the
whole address, so it sets the address in one step, and the rule sees both new fields together:
*)

let stockholm: PostCode = ValueLens.TryCreate "11122" |> Result.value

let movedToSweden =
    Optic.set checkedAddress_ { Country = Sweden; PostCode = stockholm } account

(*** hide ***)
check "movedToSweden" (movedToSweden |> Result.map (_.Address.Country)) (Ok Sweden)
check "map" (Optic.map postCodeText_ (fun code -> code + "0") account) (Error [ PostCodeLength 4 ])

(**
`Optic.map` reads a part, applies a function, and sets the result through the same rules:
`Optic.map postCodeText_ (fun code -> code + "0") account` is `Error [PostCodeLength 4]`.

## Where the guarantee ends

- A lens checks the changes made through it. `{ account with Address = ... }` still compiles and
  skips the address rule. To rule that out too, give the address a private case and a `Value_` that
  runs `checkAddress`, as step 1 does for single values.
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
